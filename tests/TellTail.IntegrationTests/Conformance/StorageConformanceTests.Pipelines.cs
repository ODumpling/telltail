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
          { "timestamp": "2026-12-03T10:01:00Z", "service": "api", "message": "user=alice took 120ms", "Code": "42", "Http": { "Status": 200 } },
          { "timestamp": "2026-12-03T10:02:00Z", "service": "api", "level": "Error", "message": "user=bob took 3400ms", "Code": "-1.5e3", "Http": { "Status": 500 } },
          { "timestamp": "2026-12-03T10:05:00Z", "service": "web", "level": "Error", "message": "user=alice took 80ms", "Code": 42, "Http": { "Status": "x" } }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-03T11:00:00Z", "service": "web", "message": "user=carol took 7ms", "Code": " 42" },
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
            """[{"name":"user","type":"string","kind":"group"},{"name":"n","type":"number","kind":"aggregate"},{"name":"total","type":"number","kind":"aggregate"}]""",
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
    // 25.8 reads a subnormal number (4.9e-324) as 0, written in a query too: equal to it everywhere, but not over 0 there.
    [InlineData("to_number(Code) > 1e-300", new[] { "user=alice took 120ms", "user=dave took 1ms, user=eve took 2ms", "big", "precise" })]
    [InlineData("to_number(Code) < 0", new[] { "user=bob took 3400ms" })]
    [InlineData("to_number(Code) = 7", new[] { "user=dave took 1ms, user=eve took 2ms" })]
    [InlineData("to_number(Code) = 1.2345678901234568e29", new[] { "big" })]
    [InlineData("to_number(Code) = 0.1", new[] { "precise" })]
    [InlineData("to_number(Code) = 4.9e-324", new[] { "tiny" })]
    [InlineData("has(Code) and to_number(Code) = null", new[] { "user=alice took 80ms", "user=carol took 7ms", "no user here", "user=bob took 15ms" })]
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
            """[{"name":"time(1h)","type":"time","kind":"group"},{"name":"n","type":"number","kind":"aggregate"},{"name":"half","type":"number","kind":"aggregate"}]""",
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

    private async Task<JsonElement> PipelineAsync(string query)
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        var response = await data.Client.PostAsJsonAsync("/api/query", new { query }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
