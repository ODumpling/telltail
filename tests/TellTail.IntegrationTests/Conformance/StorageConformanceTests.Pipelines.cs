using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary><c>POST /api/query</c>: piped queries (<c>filter | stage | ...</c>), each one statement on the store.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Three hours of events in three batches (embedded: two segments, then hot).
    private static readonly Batch[] PipelineData =
    [
        """
        [
          { "timestamp": "2026-12-03T10:01:00Z", "service": "api", "message": "user=alice took 120ms", "Code": "42", "Http": { "Status": 200 }, "Big": 9007199254740992, "Huge": 1e308, "Tags": ["a", "b", "c"], "Neg": -9007199254740992, "Edge": 18446744073709551615, "Zeros": "00000000000000000001.25" },
          { "timestamp": "2026-12-03T10:02:00Z", "service": "api", "level": "Error", "message": "user=bob took 3400ms", "Code": "-1.5e3", "Http": { "Status": 500 }, "Big": 9007199254740993, "Huge": 1e308, "Tags": [], "Neg": -9007199254740993, "Edge": 18446744073709551616.0, "Zeros": "-1.25e0000000000000000000003" },
          { "timestamp": "2026-12-03T10:05:00Z", "service": "web", "level": "Error", "message": "user=alice took 80ms", "Code": 42, "Http": { "Status": "x" }, "Big": "9007199254740993", "Tags": "xy", "Zeros": "6.15e-2" }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-03T11:00:00Z", "service": "web", "message": "user=carol took 7ms", "Code": " 42", "Zeros": "9007199254740993.0000000000000000001" },
          { "timestamp": "2026-12-03T11:30:00Z", "service": "db", "level": "Error", "message": "no user here", "Code": "1e999" }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-03T12:00:00Z", "service": "api", "level": "Warning", "message": "user=bob took 15ms", "Code": "0x1F" },
          { "timestamp": "2026-12-03T12:10:00Z", "level": "Error", "message": "user=dave took 1ms, user=eve took 2ms", "Code": "007" },
          { "timestamp": "2026-12-03T12:20:00Z", "service": "db", "message": "big", "Code": "123456789012345678901234567890" },
          { "timestamp": "2026-12-03T12:30:00Z", "service": "db", "message": "precise", "Code": "0.1000000000000000055511151231257827" },
          { "timestamp": "2026-12-03T12:40:00Z", "service": "db", "message": "tiny", "Code": "4.9e-324" }
        ]
        """,
    ];

    [Fact]
    public async Task Pipelines_parse_compute_group_and_sort()
    {
        var result = await PipelineAsync(
            "@Level = 'Error' | parse @Message 'user=(\\w+) took (\\d+)ms' as user, ms | stats count(*) as n, sum(to_number(ms)) as total by user | sort total desc");

        Assert.Equal(
            """[{"name":"user","type":"string","kind":"group"},{"name":"n","type":"number","kind":"aggregate","of":"count(*)"},{"name":"total","type":"number","kind":"aggregate","of":"sum(to_number(ms))"}]""",
            result.GetProperty("columns").GetRawText());
        Assert.Equal(["bob|1|3400", "alice|1|80", "dave|1|1", "null|1|null"], Rows(result));
        Assert.False(result.TryGetProperty("drilldown", out var drilldown) && drilldown.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task Pipelines_without_stats_list_events_newest_first()
    {
        var sorted = await PipelineAsync("| parse @Message 'took (\\d+)ms' as ms | eval n = to_number(ms) | where n >= 80 | fields @Timestamp, @Service, n | sort n desc | limit 3");
        var newest = await PipelineAsync("@Service = 'api' | eval c = Code, `ok?` = if Http.Status < 400 then 'yes' else 'no'");

        Assert.Equal(
            """[{"name":"@Timestamp","type":"time","kind":"group"},{"name":"@Service","type":"string","kind":"group"},{"name":"n","type":"number","kind":"group"}]""",
            sorted.GetProperty("columns").GetRawText());
        Assert.Equal(["10:02|api|3400", "10:01|api|120", "10:05|web|80"], Rows(sorted));
        Assert.Equal(
            ["12:00|Warning|user=bob took 15ms|0x1F|no", "10:02|Error|user=bob took 3400ms|-1.5e3|no", "10:01|Information|user=alice took 120ms|42|yes"],
            Rows(newest));
        Assert.Equal("json", newest.GetProperty("columns")[3].GetProperty("type").GetString());
    }

    /// <summary>
    /// A parse field is extract() of its group, on every store as in memory: the first match's group, <c>''</c> for a
    /// group that took no part in it, null without a match.
    /// </summary>
    [Fact]
    public async Task Parse_picks_out_what_extract_does_in_memory()
    {
        const string Pattern = "(no )?user[= ](\\w+)(, user=(\\w+))?";
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        var result = await PipelineAsync($"| parse @Message '{Pattern}' as no, who, rest, other | fields @Message, no, who, rest, other | limit 100");

        var matcher = TqlRegex.CompileExtract(Pattern);
        string?[][] expected =
        [
            .. data.Committed.ToArray().OrderByDescending(e => e.Timestamp)
                .Select(e => new[] { e.Message, matcher.Extract(e.Message), matcher.Extract(e.Message, 2), matcher.Extract(e.Message, 3), matcher.Extract(e.Message, 4) }),
        ];
        string?[][] actual = [.. result.GetProperty("rows").EnumerateArray().Select(r => r.EnumerateArray().Select(v => v.GetString()).ToArray())];
        Assert.Equal(expected, actual);
        Assert.Contains(actual, r => r[1] == "no " && r[2] == "here" && r[3] == "");
        Assert.Contains(actual, r => r[1] == "" && r[2] == "dave" && r[3] == "" && r[4] == "");
        Assert.Contains(actual, r => r[1] is null && r[2] is null);
    }

    /// <summary>to_number() reads the same numbers on every store and in live tail; anything else is null.</summary>
    [Theory]
    // A subnormal number (4.9e-324) is no larger than 1e-300, but larger than 0 (on 25.8 too: it reads with precise float
    // parsing, as a number written in the query itself does, #345).
    [InlineData("to_number(Code) > 1e-300", new[] { "user=alice took 120ms", "user=dave took 1ms, user=eve took 2ms", "big", "precise" })]
    [InlineData("to_number(Code) < 0", new[] { "user=bob took 3400ms" })]
    [InlineData("to_number(Code) = 7", new[] { "user=dave took 1ms, user=eve took 2ms" })]
    [InlineData("to_number(Code) = 1.2345678901234568e29", new[] { "big" })]
    [InlineData("to_number(Code) = 0.1", new[] { "precise" })]
    [InlineData("to_number(Code) > 0 and to_number(Code) < 1e-300", new[] { "tiny" })]
    [InlineData("has(Code) and to_number(Code) = null", new[] { "user=alice took 80ms", "user=carol took 7ms", "no user here", "user=bob took 15ms" })]
    // 25.8's fast float parsing misreads 20 or more leading zeros, some ordinary decimals (6.15e-2) and numbers of 20 or
    // more significant digits past halfway between two doubles.
    [InlineData("to_number(Zeros) = 1.25", new[] { "user=alice took 120ms" })]
    [InlineData("to_number(Zeros) = -1250", new[] { "user=bob took 3400ms" })]
    [InlineData("to_number(Zeros) = 0.0615", new[] { "user=alice took 80ms" })]
    [InlineData("to_number(Zeros) > 9007199254740992", new[] { "user=carol took 7ms" })]
    public async Task To_number_reads_text_as_a_number(string filter, string[] messages)
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        Assert.Equal(messages.Order(), (await MessagesAsync(data, filter)).Order());
    }

    [Fact]
    public async Task Stats_columns_filter_sort_and_compute_after_stats()
    {
        var byStatus = await PipelineAsync("| stats count(*) by Http.Status as s | where s > 100 or s = 'x' | sort s desc");
        var hourly = await PipelineAsync("| stats count(*) as n by time(1h) | eval half = n / 2 | where half >= 1");
        var computed = await PipelineAsync("| eval kb = length(@Message) / 2 | stats sum(kb), max(kb) as top by @Service | where sum(kb) > 10 | fields @Service, top, sum(kb) / top as ratio | sort ratio");

        Assert.Equal(["500|1", "200|1", "x|1"], Rows(byStatus));
        Assert.Equal(
            """[{"name":"time(1h)","type":"time","kind":"group"},{"name":"n","type":"number","kind":"aggregate","of":"count(*)"},{"name":"half","type":"number","kind":"aggregate"}]""",
            hourly.GetProperty("columns").GetRawText());
        Assert.Equal(["10:00|3|1.5", "11:00|2|1", "12:00|5|2.5"], Rows(hourly));

        // Halves of the messages' lengths: api 10.5, 10, 9; web 10, 9.5; db 6, 1.5, 3.5, 2; none 18.5.
        Assert.Equal(["null|18.5|1", "web|10|1.95", "db|6|2.167", "api|10.5|2.81"], Rows(computed).Select(r => string.Join('|', r.Split('|').Select(Round))));
        static string Round(string value) => double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var d) ? Math.Round(d, 3).ToString(System.Globalization.CultureInfo.InvariantCulture) : value;
    }

    /// <summary>A lookup table's columns join on the text of each event's value: the first row of a key, empty cells null.</summary>
    [Fact]
    public async Task Lookups_join_an_uploaded_table()
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        var put = await data.Client.PutAsync(
            "/api/lookup-tables/pipe-owners",
            new StringContent("service,team,tier\napi,core,1\nweb,,2\napi,dup,3\n,nobody,4\nAPI,upper,5\n", Encoding.UTF8, "text/csv"),
            Ct);
        put.EnsureSuccessStatusCode();

        var grouped = await PipelineAsync("| lookup `pipe-owners` on service = @Service | stats count(*) by team, tier | sort count(*) desc");
        var filtered = await PipelineAsync("| lookup 'pipe-owners' on service = lower(@Service) | where tier = '1' | fields @Message, team");
        var unknown = await data.Client.PostAsJsonAsync("/api/query", new { query = "| lookup nope on a = @Service" }, Ct);

        Assert.Equal(["null|null|5", "core|1|3", "null|2|2"], Rows(grouped));
        Assert.Equal(["user=bob took 15ms|core", "user=bob took 3400ms|core", "user=alice took 120ms|core"], Rows(filtered));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("There's no lookup table named nope.", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    /// <summary>A lookup can look up a column an earlier one gave (a second join, on the first's column).</summary>
    [Fact]
    public async Task Lookups_look_up_what_an_earlier_lookup_gave()
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        foreach (var (name, csv) in new[] { ("pipe-owners", "service,team,tier\napi,core,1\nweb,,2\napi,dup,3\n,nobody,4\nAPI,upper,5\n"), ("pipe-leads", "team,lead\ncore,ann\ndup,bo\n") })
        {
            var put = await data.Client.PutAsync($"/api/lookup-tables/{name}", new StringContent(csv, Encoding.UTF8, "text/csv"), Ct);
            put.EnsureSuccessStatusCode();
        }

        var chained = await PipelineAsync("| lookup `pipe-owners` on service = @Service | lookup `pipe-leads` on team = team | stats count(*) by lead");

        Assert.Equal(["null|7", "ann|3"], Rows(chained));
    }

    /// <summary>
    /// A where stage before stats picks events as the filter does: a search of @Message there finds what it does in the
    /// filter (embedded: skipping the segments its sidecars rule out), and a search of a field (eval, parse, lookup)
    /// searches the field, whatever it is named or was defined as before.
    /// </summary>
    [Fact]
    public async Task Where_stages_search_messages_and_fields()
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        var put = await data.Client.PutAsync(
            "/api/lookup-tables/pipe-owners",
            new StringContent("service,team,tier\napi,core,1\nweb,,2\napi,dup,3\n,nobody,4\nAPI,upper,5\n", Encoding.UTF8, "text/csv"),
            Ct);
        put.EnsureSuccessStatusCode();

        (string Query, string[] Rows)[] cases =
        [
            ("| where 'alice' | stats count(*)", ["2"]),
            ("@Message search 'carol' | stats count(*)", ["1"]),
            ("| where @Message search 'carol' | stats count(*)", ["1"]),
            ("| where 'carol' | fields @Message", ["user=carol took 7ms"]),
            ("| eval Message = 'carol everywhere' | where Message ci_contains 'carol' | stats count(*)", ["10"]),
            ("| eval m = @Message | eval m = 'carol' | where m search 'carol' | stats count(*)", ["10"]),
            ("| parse @Message 'user=(\\w+)' as u | where u ci_contains 'alice' | stats count(*)", ["2"]),
            ("| lookup `pipe-owners` on service = @Service | where team ci_contains 'core' and 'took 1' | stats count(*)", ["2"]),
        ];

        foreach (var (query, rows) in cases)
        {
            Assert.Equal(rows, Rows(await PipelineAsync(query)));
        }
    }

    /// <summary>
    /// After stats, an attribute's group compares with an integer a double can't hold exactly (2^53 + 1) as it does
    /// before stats: a stored integer exactly, text never.
    /// </summary>
    [Fact]
    public async Task Stats_columns_compare_with_large_integers_exactly()
    {
        var equal = await PipelineAsync("| stats count(*) by Big | where Big = 9007199254740993");
        var above = await PipelineAsync("| stats count(*) by Big | where 9007199254740992 < Big");
        var listed = await PipelineAsync("| stats count(*) by Big | where Big in [9007199254740993, 'x']");
        var text = await PipelineAsync("| stats count(*) by Big | where Big = '9007199254740993'");
        var before = await PipelineAsync("Big = 9007199254740993 | stats count(*) by Big");

        Assert.Equal(["9007199254740993|1"], Rows(equal));
        Assert.Equal(["9007199254740993|1"], Rows(above));
        Assert.Equal(["9007199254740993|1"], Rows(listed));
        Assert.Equal(JsonValueKind.Number, equal.GetProperty("rows")[0][0].ValueKind);
        Assert.Equal(JsonValueKind.String, text.GetProperty("rows")[0][0].ValueKind);
        Assert.Equal(Rows(equal), Rows(before));
    }

    /// <summary>
    /// Unsorted, a pipeline's stats rows are in the order of a select of the same groups (Sol r5): keys tied on the first
    /// aggregate as they are, an attribute's by its JSON text (a string's quote before a number's digits), so a limit
    /// keeps the rows it keeps there.
    /// </summary>
    [Fact]
    public async Task Stats_rows_are_in_the_order_of_a_select()
    {
        // first(Neg) of the levels ties as doubles (-2^53 and -2^53 - 1), and is ordered as a select orders it (Opus, Sol r6).
        foreach (var (aggregate, key) in new[] { ("count(*)", "Http.Status"), ("count(*)", "Code"), ("first(Neg)", "@Level"), ("last(Big)", "@Service") })
        {
            var select = await PipelineAsync($"select {aggregate} group by {key}");
            var piped = await PipelineAsync($"| stats {aggregate} by {key}");
            var selectLimited = await PipelineAsync($"select {aggregate} group by {key} limit 2");
            var pipedLimited = await PipelineAsync($"| stats {aggregate} by {key} | limit 2");

            Assert.Equal(Rows(select), Rows(piped));
            Assert.Equal(Rows(selectLimited), Rows(pipedLimited));
        }

        Assert.Equal(["x|1", "200|1", "500|1"], Rows(await PipelineAsync("Http.Status != null | stats count(*) by Http.Status")));
    }

    /// <summary>An aggregate that isn't finite (a sum past a double's range) is null, as the result shows it, also to where.</summary>
    [Fact]
    public async Task Stats_numbers_that_arent_finite_are_null()
    {
        var none = await PipelineAsync("| stats sum(Huge) as n by @Service | where n = null | sort @Service");
        var some = await PipelineAsync("| stats sum(Huge) as n by @Service | where n != null");

        Assert.Equal(["api|null", "db|null", "web|null", "null|null"], Rows(none));
        Assert.Empty(Rows(some));
    }

    /// <summary>After stats, a column of <c>@Level</c> orders by severity, as <c>@Level</c> does before stats.</summary>
    [Fact]
    public async Task Stats_columns_of_the_level_order_by_severity()
    {
        var after = await PipelineAsync("| stats count(*) by @Level as l | where l >= 'warning' | sort count(*)");
        var flipped = await PipelineAsync("| stats count(*) by @Level as l | where 'Information' >= l");
        var before = await PipelineAsync("@Level >= 'Warning' | stats count(*) by @Level as l | sort count(*)");

        Assert.Equal(["Warning|1", "Error|4"], Rows(after));
        Assert.Equal(["Information|5"], Rows(flipped));
        Assert.Equal(Rows(before), Rows(after));
    }

    /// <summary>After stats, length() of an attribute's column is as before: text's length, an array's elements.</summary>
    [Fact]
    public async Task Stats_columns_of_attributes_have_their_length()
    {
        var after = await PipelineAsync("| stats count(*) by Tags | where length(Tags) >= 0 | eval n = length(Tags) | fields n | sort n");
        var before = await PipelineAsync("length(Tags) >= 0 | eval n = length(Tags) | stats count(*) by n | fields n | sort n");

        Assert.Equal(["0", "2", "3"], Rows(after));
        Assert.Equal(Rows(before), Rows(after));
    }

    /// <summary>
    /// A lookup's value that reads the event only where it doesn't count (a branch a constant condition never takes) is
    /// the same for every event: each joins that row, on a store that folds it to a constant too.
    /// </summary>
    [Fact]
    public async Task Lookups_join_on_a_value_the_same_for_every_event()
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        var put = await data.Client.PutAsync("/api/lookup-tables/pipe-owners", new StringContent("service,team,tier\napi,core,1\nweb,,2\napi,dup,3\n,nobody,4\nAPI,upper,5\n", Encoding.UTF8, "text/csv"), Ct);
        put.EnsureSuccessStatusCode();

        var folded = await PipelineAsync("| lookup `pipe-owners` on service = if starts_with('api', 'a') then 'api' else @Service | stats count(*) by team");
        var nullTest = await PipelineAsync("| eval k = if @Level = null then 'api' else 'web' | lookup `pipe-owners` on service = k | stats count(*) by team");

        Assert.Equal(["core|10"], Rows(folded));
        Assert.Equal(["null|10"], Rows(nullTest));
    }

    /// <summary>Integers a double can't tell apart sort by their exact value, before stats and after.</summary>
    [Fact]
    public async Task Large_integers_sort_by_their_exact_value()
    {
        var rows = await PipelineAsync("has(Neg) | fields Neg | sort Neg");
        var grouped = await PipelineAsync("| stats count(*) by Neg | where Neg != null | sort Neg desc");

        Assert.Equal(["-9007199254740993", "-9007199254740992"], Rows(rows));
        Assert.Equal(["-9007199254740992|1", "-9007199254740993|1"], Rows(grouped));
    }

    /// <summary>
    /// 2^64 - 1 (an unsigned integer) and 2^64 (a double, which a store may write as its digits) are the same double: the
    /// double is the larger, and a key compares with an integer of 2^64 as its attribute does before stats.
    /// </summary>
    [Fact]
    public async Task Integers_and_doubles_at_two_to_the_64_keep_their_order()
    {
        const string Groups = "| stats count(*) by Edge, @Message | where Edge != null";
        var before = await PipelineAsync("Edge = 18446744073709551616 | fields @Message");
        var after = await PipelineAsync($"{Groups} | where Edge = 18446744073709551616 | fields @Message");
        var descending = await PipelineAsync($"{Groups} | sort Edge desc | fields @Message");
        var ascending = await PipelineAsync($"{Groups} | sort Edge | fields @Message");
        var rows = await PipelineAsync("has(Edge) | sort Edge desc | fields @Message");

        string[] bob = ["user=bob took 3400ms"], both = ["user=bob took 3400ms", "user=alice took 120ms"];
        Assert.Equal(bob, Rows(before));
        Assert.Equal(bob, Rows(after));
        Assert.Equal(both, Rows(descending));
        Assert.Equal(both.Reverse(), Rows(ascending));
        Assert.Equal(both, Rows(rows));
    }

    /// <summary>
    /// After stats, the first or last <c>@Level</c> orders by severity; typeof() of an attribute's column is its value's
    /// type; count(distinct) counts a field called distinct.
    /// </summary>
    [Fact]
    public async Task Stats_columns_of_levels_and_attributes_keep_their_meaning()
    {
        var first = await PipelineAsync("| stats first(@Level) as l by @Service | where l >= 'Warning' | sort @Service");
        var types = await PipelineAsync("| stats count(*) by Tags | eval t = typeof(Tags) | fields t | sort t");
        var distinct = await PipelineAsync("| eval distinct = @Service | stats count(distinct)");

        Assert.Equal(["db|Error", "web|Error", "null|Error"], Rows(first));
        Assert.Equal(["array", "array", "string", "null"], Rows(types));
        Assert.Equal(["9"], Rows(distinct));
    }

    /// <summary>parse takes up to eight groups, the last as the stores and live tail pick it out.</summary>
    [Fact]
    public async Task Parse_takes_eight_groups()
    {
        const string Pattern = "(u)(s)(e)(r)(=)(\\w)(\\w)(\\w+)";
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        var result = await PipelineAsync($"| parse @Message '{Pattern}' as a, b, c, d, e, f, g, h | fields @Message, h | limit 100");

        var matcher = TqlRegex.CompileExtract(Pattern);
        string?[][] expected = [.. data.Committed.ToArray().OrderByDescending(e => e.Timestamp).Select(e => new[] { e.Message, matcher.Extract(e.Message, 8) })];
        string?[][] actual = [.. result.GetProperty("rows").EnumerateArray().Select(r => r.EnumerateArray().Select(v => v.GetString()).ToArray())];
        Assert.Equal(expected, actual);
        Assert.Contains(actual, r => r[1] == "ice");
    }

    private async Task<JsonElement> PipelineAsync(string query)
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        var response = await data.Client.PostAsJsonAsync("/api/query", new { query }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
