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
    public async Task Aggregates_expressions()
    {
        // Elapsed + Status: 300, 800, 250, 400 ("slow", a missing Elapsed and a missing Status are null).
        var result = await QueryAsync(new
        {
            query = "select sum(Elapsed / 10), sum(if @Level = 'Error' then 1 else 0), count(Elapsed * 1), max(-Elapsed), "
                + "avg(Elapsed + Status), sum(Elapsed / (Status - 200)), count(distinct Elapsed % 100), percentile(Elapsed * 2, 50)",
        });

        Assert.Equal("[[105,2,5,-50,437.5,1,2,400]]", result.GetProperty("rows").GetRawText());
        Assert.Equal("sum(if (@Level = 'Error') then 1 else 0)", result.GetProperty("columns")[1].GetProperty("name").GetString());
    }

    /// <summary>
    /// Aggregates and groups of comparisons that read a value as more than one type, and of <c>length()</c>, which
    /// ClickHouse reads once for all of them (#223): over <see cref="FilterCases.ComparisonEvents"/>.
    /// </summary>
    [Fact]
    public async Task Aggregates_comparisons_of_every_type()
    {
        var data = await Backend.DatasetAsync("comparisons", FilterCases.ComparisonEvents);
        async Task<JsonElement> Query(string query)
        {
            var response = await data.Client.PostAsJsonAsync("/api/query", new { query }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }

        // length(s): 5, 2, 3, 0, 0, 1, 2, 2, 2 (text and arrays), null for the other 9 events.
        var totals = await Query(
            "select count(*), sum(if a = b then 1 else 0), sum(if length(s) > 1 then 1 else 0), sum(length(s)), count(length(s)), "
            + "count(distinct length(s)), sum(if a in [1, 'x', true, null] then 1 else 0), sum(if n = 9007199254740993 then 1 else 0)");
        var filtered = await Query("select count(*), max(length(s)) where length(s) > 1 and a != b");
        var compared = await Query("select count(*) group by if a = b then 'equal' else 'other'");
        var lengths = await Query("select count(*) where a = b group by length(s)");

        Assert.Equal("[[18,6,6,17,9,5,9,2]]", totals.GetProperty("rows").GetRawText());
        Assert.Equal("[[4,3]]", filtered.GetProperty("rows").GetRawText());
        Assert.Equal(["equal|6", "other|12"], Rows(compared).Order());
        Assert.Equal(["0|2", "2|1", "5|1", "null|2"], Rows(lengths).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Groups_by_expressions()
    {
        var numbers = await QueryAsync(new { query = "select count(*) group by Status / 100" });
        var text = await QueryAsync(new { query = "select count(*), sum(Elapsed) group by if Status >= 500 then 'error' else 'ok'" });
        var compared = await QueryAsync(new { query = "select count(*) where Elapsed > Status / 2" });

        Assert.Equal("""[{"name":"Status / 100","type":"number","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}]""", numbers.GetProperty("columns").GetRawText());
        Assert.Equal("[[2,3],[5,2],[4.04,1],[null,1]]", numbers.GetProperty("rows").GetRawText());
        Assert.Equal("""[["ok",5,750],["error",2,300]]""", text.GetProperty("rows").GetRawText());
        Assert.Equal("[[2]]", compared.GetProperty("rows").GetRawText());
    }

    /// <summary>A heatmap panel's shape: time × a number rounded down to a bucket (a latency histogram over time).</summary>
    [Fact]
    public async Task Groups_by_time_and_a_number_bucket()
    {
        // Elapsed 100, 300, 50 at 10:00; 200 at 11:00; "slow" (text: no bucket) and 400 at 12:00.
        var result = await QueryAsync(new { query = "select count(*) where has(Elapsed) group by time(1h), Elapsed - Elapsed % 200" });

        // Named in canonical form, the remainder in parentheses.
        Assert.Equal(
            """[{"name":"time(1h)","type":"time","kind":"group"},{"name":"Elapsed - (Elapsed % 200)","type":"number","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}]""",
            result.GetProperty("columns").GetRawText());
        Assert.Equal(["10:00|0|2", "10:00|200|1", "11:00|200|1", "12:00|400|1", "12:00|null|1"], Rows(result));
    }

    /// <summary>
    /// Negative and fractional values bucket the same on every store: <c>%</c> keeps the value's sign, so the bucket
    /// rounds toward zero (and never comes out as -0), and the documented floor form rounds down.
    /// </summary>
    [Fact]
    public async Task Number_buckets_of_negative_and_fractional_values()
    {
        var data = await Backend.DatasetAsync("number-buckets", """
            [
              { "timestamp": "2026-12-03T10:01:00Z", "message": "a", "Delta": -150 },
              { "timestamp": "2026-12-03T10:02:00Z", "message": "b", "Delta": 150.5 },
              { "timestamp": "2026-12-03T10:03:00Z", "message": "c", "Delta": -250 },
              { "timestamp": "2026-12-03T10:04:00Z", "message": "d", "Delta": -200 },
              { "timestamp": "2026-12-03T10:05:00Z", "message": "e", "Delta": 350.25 },
              { "timestamp": "2026-12-03T10:06:00Z", "message": "f", "Delta": -0.5 }
            ]
            """);

        async Task<string[]> BucketsAsync(string key)
        {
            var response = await data.Client.PostAsJsonAsync("/api/query", new { query = $"select count(*) where has(Delta) group by time(1h), {key}" }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            // Groups of equal count in any order.
            return [.. Rows(await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).Order(StringComparer.Ordinal)];
        }

        // Toward zero: -150, 150.5 and -0.5 share bucket 0; -250 and -200 are -200; 350.25 is 200.
        Assert.Equal(["10:00|-200|2", "10:00|0|3", "10:00|200|1"], await BucketsAsync("Delta - Delta % 200"));
        // Down: -250 is -400; -200, -150 and -0.5 are -200; 150.5 is 0; 350.25 is 200.
        Assert.Equal(["10:00|-200|3", "10:00|-400|1", "10:00|0|1", "10:00|200|1"], await BucketsAsync("Delta - (Delta % 200 + 200) % 200"));
    }

    [Fact]
    public async Task Groups_by_functions()
    {
        // 2026-12-03 is a Thursday (4).
        var times = await QueryAsync(new { query = "select count(*) group by hour_of_day(@Timestamp), day_of_week(@Timestamp)" });
        var users = await QueryAsync(new { query = "select count(*) where starts_with(UserId, 'u') group by upper(UserId), typeof(Elapsed)" });

        Assert.Equal(
            """[{"name":"hour_of_day(@Timestamp)","type":"number","kind":"group"},{"name":"day_of_week(@Timestamp)","type":"number","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}]""",
            times.GetProperty("columns").GetRawText());
        Assert.Equal("[[10,4,3],[12,4,3],[11,4,1]]", times.GetProperty("rows").GetRawText());
        Assert.Equal("""[["U1","number",2],["U1",null,1],["U2","number",1],["U3","number",1]]""", users.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Zero_and_negative_zero_results_group_and_count_as_one()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data, """[{ "message": "a", "n": 1 }, { "message": "b", "n": -1 }, { "message": "c", "n": 0 }, { "message": "d", "n": -0.0 }]""");

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(*), count(distinct n * 0) group by n * 0" }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[0,4,1]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Infinite_and_missing_results_group_and_count_as_null()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data, """[{ "message": "a", "n": 1e300 }, { "message": "b", "n": -1e300 }, { "message": "c" }, { "message": "d", "n": 2 }]""");

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(*), count(n * 1e300 / 1e300), count(distinct n * 1e300 / 1e300) group by n * 1e300 / 1e300" }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[null,3,0,0],[2,1,1,1]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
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

    /// <summary>An infinite or NaN aggregate shows as null and orders with the nulls, last, whether selected or not.</summary>
    [Theory]
    [InlineData("select count(*), sum(big) group by @Service order by sum(big) desc", "[[\"c\",1,1],[\"a\",2,null],[\"b\",2,null]]")]
    [InlineData("select count(*), sum(big) group by @Service order by sum(big)", "[[\"c\",1,1],[\"a\",2,null],[\"b\",2,null]]")]
    [InlineData("select count(*) group by @Service order by sum(big) desc", "[[\"c\",1],[\"a\",2],[\"b\",2]]")]
    [InlineData("select sum(big), count(*) group by @Service", "[[\"c\",1,1],[\"a\",null,2],[\"b\",null,2]]")]
    public async Task Infinite_aggregates_order_as_null(string query, string rows)
    {
        // One shared server for the cases (a server per case outlives the test and adds up across backends).
        var data = await Backend.DatasetAsync("infinite-aggregates", """
            [{ "message": "a", "service": "a", "big": 1e308 }, { "message": "a", "service": "a", "big": 1e308 },
             { "message": "b", "service": "b", "big": -1e308 }, { "message": "b", "service": "b", "big": -1e308 },
             { "message": "c", "service": "c", "big": 1 }]
            """);

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(rows, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    /// <summary>Objects and arrays holding a whole double of 2^64 to 1e21 count as values in aggregates too (#218).</summary>
    [Fact]
    public async Task Objects_with_huge_whole_numbers_count_in_aggregates()
    {
        var data = await Backend.DatasetAsync("arrays", FilterCases.ArrayEvents);

        var response = await data.Client.PostAsJsonAsync(
            "/api/query", new { query = "select count(Obj), count(distinct Big), count(distinct Obj.c), count(*) where has(Big)" }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[1,1,1,1]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Equal_numbers_group_together_with_the_same_key_on_every_backend()
    {
        // Two batches: embedded stores keep them in a segment and the hot table.
        var data = Backend.New();
        await Backend.SeedAsync(
            data,
            """
            [{ "message": "a", "n": 1 }, { "message": "b", "n": 1.0 }, { "message": "c", "n": 1e0 }, { "message": "d", "n": 100 },
             { "message": "e", "n": 1e2 }, { "message": "f", "n": 0 }, { "message": "g", "n": -0.0 }, { "message": "h", "n": 1.50 }]
            """,
            """
            [{ "message": "i", "n": 9007199254740993 }, { "message": "j", "n": 9007199254740992 }, { "message": "k", "n": 1e400 },
             { "message": "l", "n": 1e19 }, { "message": "m", "n": 10000000000000000000 }, { "message": "n", "n": 0.1 },
             { "message": "o", "n": 1e300 }, { "message": "p", "n": "1" }, { "message": "q", "n": 1e20 },
             { "message": "r", "n": 100000000000000000000 }, { "message": "s", "n": 1.2345678901234567e17 },
             { "message": "t", "n": 123456789012345664 }, { "message": "u", "n": 9223372036854775808.0 },
             { "message": "v", "n": 9223372036854775808 }, { "message": "w", "n": -9223372036854775808.0 },
             { "message": "x", "n": -9223372036854775808 }]
            """);

        var grouped = await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(*), min(n) group by n" }, Ct);
        var distinct = await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(distinct n), count(*) where n = 1e20 and has(n) and n != null" }, Ct);

        // Groups with equal counts come in key order, and keys beyond the integers are double text that differs
        // between backends (1e+20, 1e20), so compare the rows as a set.
        string[] expected =
        [
            "[1,3,1]", "[-9223372036854775808,2,-9.223372036854776E+18]", "[0,2,0]", "[100,2,100]", "[10000000000000000000,2,1E+19]",
            "[123456789012345664,2,1.2345678901234566E+17]", "[1E+20,2,1E+20]", "[9223372036854775808,2,9.223372036854776E+18]",
            "[\"1\",1,null]", "[0.1,1,0.1]", "[1.5,1,1.5]", "[1.7976931348623157E+308,1,1.7976931348623157E+308]", "[1E+300,1,1E+300]",
            "[9007199254740992,1,9007199254740992]", "[9007199254740993,1,9007199254740992]",
        ];
        var rows = (await grouped.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray().Select(r => r.GetRawText());
        Assert.Equal(expected.Order(StringComparer.Ordinal), rows.Order(StringComparer.Ordinal));
        Assert.Equal("[[1,2]]", (await distinct.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    // The Events histogram's query (web `lib/histogram.ts`): per level and bucket, it must add up to exactly the events
    // the list pages through for the same filter, signals and bounds (from inclusive, to exclusive; boundaries on event
    // times).
    [Theory]
    [InlineData("", null, null, "5m", null)]
    [InlineData("@Level = 'Error' or @Service = 'web'", null, null, "1d", null)]
    [InlineData("Status >= 404 or 'a'", "2026-12-03T10:02:00Z", "2026-12-03T12:10:00Z", "1m", null)]
    [InlineData("", "2026-12-03T10:02:00Z", "2026-12-03T12:10:00Z", "2h", null)]
    [InlineData("has(UserId)", "2026-12-03T11:05:00Z", null, "30s", null)]
    [InlineData("not @Level = 'Error'", null, "2026-12-03T10:40:00Z", "15m", null)]
    [InlineData("", null, null, "1h", "@Service = 'api'")]
    [InlineData("@Level = 'Error' or Status = 404", "2026-12-03T10:00:00Z", "2026-12-03T12:20:00Z", "5m", "@Service = 'api' or @Service = 'web'")]
    public async Task Histogram_counts_match_the_event_list(string filter, string? from, string? to, string bucket, string? signal)
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        int[]? signals = null;
        if (signal is not null)
        {
            var created = await data.Client.PostAsJsonAsync("/api/signals", new { title = Guid.NewGuid().ToString(), filter = signal }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            signals = [(await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32()];
        }

        var listed = new Dictionary<string, int>();
        string? after = null;
        do
        {
            var url = $"/api/events?limit=2&filter={Uri.EscapeDataString(filter)}"
                + (from is null ? "" : $"&from={Uri.EscapeDataString(from)}")
                + (to is null ? "" : $"&to={Uri.EscapeDataString(to)}")
                + (after is null ? "" : $"&after={Uri.EscapeDataString(after)}")
                + (signals is null ? "" : $"&signals={signals[0]}");
            var page = await data.Client.GetFromJsonAsync<JsonElement>(url, Ct);
            foreach (var e in page.GetProperty("events").EnumerateArray())
            {
                var level = e.GetProperty("level").GetString()!;
                listed[level] = listed.GetValueOrDefault(level) + 1;
            }

            after = page.GetProperty("next").GetString();
        }
        while (after is not null);

        var where = filter == "" ? "" : $" where ({filter})";
        var result = await QueryAsync(new { query = $"select count(*){where} group by time({bucket}), @Level", from, to, signals });
        var counted = result.GetProperty("rows").EnumerateArray()
            .GroupBy(row => row[1].GetString()!)
            .ToDictionary(g => g.Key, g => g.Sum(row => row[2].GetInt32()));

        Assert.NotEmpty(listed);
        Assert.Equal(listed.OrderBy(p => p.Key), counted.OrderBy(p => p.Key));
    }

    // Per service: api a, b, d, f (Elapsed 100, 300, 200, none; sum 600), web c, e (50, "slow"), none g (400).
    [Theory]
    [InlineData("select count(*), avg(Elapsed) group by @Service order by count(*)", "[[null,1,400],[\"web\",2,50],[\"api\",4,200]]")]
    [InlineData("select count(*) group by @Service having count(*) > 1 order by @Service desc", "[[\"web\",2],[\"api\",4]]")]
    [InlineData("select count(*) group by @Service having max(Elapsed) >= 300 and count(*) > 1", "[[\"api\",4]]")]
    [InlineData("select count(*) group by @Service having sum(Elapsed) / count(*) < 100", "[[\"web\",2]]")]
    [InlineData("select count(*) group by @Service order by sum(Elapsed) / count(*) desc", "[[null,1],[\"api\",4],[\"web\",2]]")]
    [InlineData("select count(*) group by @Service order by percentile(Elapsed, 50), @Service desc", "[[\"web\",2],[\"api\",4],[null,1]]")]
    [InlineData("select count(*) having count(*) > 1", "[[7]]")]
    [InlineData("select count(*) having count(*) > 100", "[]")]
    [InlineData("select count(*) group by time(1h) order by count(*) desc, time(1h) desc limit 2",
        "[[\"2026-12-03T12:00:00+00:00\",3],[\"2026-12-03T10:00:00+00:00\",3]]")]
    [InlineData("select count(*) group by Elapsed order by Elapsed desc", "[[400,1],[300,1],[200,1],[100,1],[50,1],[\"slow\",1],[null,1]]")]
    [InlineData("select count(*) group by Elapsed order by Elapsed", "[[50,1],[100,1],[200,1],[300,1],[400,1],[\"slow\",1],[null,1]]")]
    [InlineData("select first(@Message), last(@Message), first(Elapsed), last(Elapsed), last(UserId) group by @Service order by @Service",
        "[[\"api\",\"a\",\"f\",100,200,\"u1\"],[\"web\",\"c\",\"e\",50,\"slow\",\"u1\"],[null,\"g\",\"g\",400,400,null]]")]
    [InlineData("select count(*) group by @Service having last(Elapsed * 1) > 100 order by first(Elapsed * 1) + 1 desc", "[[null,1],[\"api\",4]]")]
    [InlineData("select last(Status), first(Status / 100), last(@Level) group by @Service order by last(Status)",
        "[[\"api\",404,2,\"Information\"],[\"web\",500,2,\"Error\"],[null,null,null,\"Information\"]]")]
    [InlineData("select first(Status), last(@EventType) where @Service = 'none'", "[[null,null]]")]
    public async Task Orders_filters_and_limits_groups(string query, string rows)
    {
        var result = await QueryAsync(new { query });

        Assert.Equal(rows, result.GetProperty("rows").GetRawText());
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task First_and_last_have_their_arguments_type()
    {
        var result = await QueryAsync(new { query = "select first(@Message), last(Elapsed), last(Status / 100), first(@Resource.host)" });

        Assert.Equal(["string", "json", "number", "string"], result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task A_query_limit_is_not_truncation_but_the_request_limit_is()
    {
        var limited = await QueryAsync(new { query = "select count(*) group by time(1h) limit 2" });
        var smaller = await QueryAsync(new { query = "select count(*) group by time(1h) limit 2", limit = 1 });
        var larger = await QueryAsync(new { query = "select count(*) group by time(1h) limit 3", limit = 5 });

        Assert.Equal((2, false), (limited.GetProperty("rows").GetArrayLength(), limited.GetProperty("truncated").GetBoolean()));
        Assert.Equal((1, true), (smaller.GetProperty("rows").GetArrayLength(), smaller.GetProperty("truncated").GetBoolean()));
        Assert.Equal((3, false), (larger.GetProperty("rows").GetArrayLength(), larger.GetProperty("truncated").GetBoolean()));
    }

    [Fact]
    public async Task First_and_last_break_ties_in_time_as_the_event_list_does()
    {
        // Same time, three batches (embedded: segments and hot): the event list orders them by id.
        var data = Backend.New();
        await Backend.SeedAsync(
            data,
            """[{ "timestamp": "2026-12-03T10:00:00Z", "message": "a", "n": 1 }, { "timestamp": "2026-12-03T10:00:00Z", "message": "b", "n": 2 }]""",
            """[{ "timestamp": "2026-12-03T10:00:00Z", "message": "c", "n": 3 }]""",
            """[{ "timestamp": "2026-12-03T10:00:00Z", "message": "d" }]""");

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "select first(@Message), last(@Message), first(n), last(n)" }, Ct);
        var list = (await data.Client.GetFromJsonAsync<EventPageDto>("/api/events?limit=10", Ct))!.Events;

        // The list is newest first.
        var messages = list.Select(e => e.Message).ToList();
        var numbers = list.Where(e => e.Attributes.ContainsKey("n")).Select(e => e.Attributes["n"].GetInt32()).ToList();
        var row = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows")[0];
        Assert.Equal(
            (messages[^1], messages[0], numbers[^1], numbers[0]),
            (row[0].GetString(), row[1].GetString(), row[2].GetInt32(), row[3].GetInt32()));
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
