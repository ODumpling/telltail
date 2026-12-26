using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>| join</c> (#341): another piped query's stats rows matched to each row by its keys' text, in one statement on the
/// store, over the same events, range and filters as the query joining them.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    /// <summary>
    /// A left join keeps every row (null where nothing matches), an inner one only the matched; a null key matches
    /// nothing, not even the joined query's null group.
    /// </summary>
    [Fact]
    public async Task Joins_keep_unmatched_rows_unless_inner_and_never_match_null()
    {
        // Errors: one each of api, web, db and the event without a service (dave). Warnings: api only.
        var left = await PipelineAsync(
            "| join (@Level = 'Error' | stats count(*) as errors by @Service) on @Service | stats count(*) as n by @Service, errors | sort n desc");
        var warned = await PipelineAsync(
            "| join (@Level = 'Warning' | stats count(*) as warnings by @Service) on @Service | stats count(*) as n by @Service, warnings | sort n desc");
        var inner = await PipelineAsync(
            "| join inner (@Level = 'Warning' | stats count(*) as warnings by @Service) on @Service | stats count(*) as n by @Service, warnings");
        var events = await PipelineAsync(
            "@Service = 'api' | join inner (@Level = 'Error' | stats count(*) as errors, sum(length(@Message)) as chars by @Service) on @Service | fields @Message, errors, chars");

        Assert.Equal(["db|1|4", "api|1|3", "web|1|2", "null|null|1"], Rows(left));
        Assert.Equal(["db|null|4", "api|1|3", "web|null|2", "null|null|1"], Rows(warned));
        Assert.Equal(["api|1|3"], Rows(inner));
        Assert.Equal(
            """[{"name":"@Message","type":"string","kind":"group"},{"name":"errors","type":"number","kind":"group","of":"count(*)"},{"name":"chars","type":"number","kind":"group","of":"sum(length(@Message))"}]""",
            events.GetProperty("columns").GetRawText());
        Assert.Equal(["user=bob took 15ms|1|20", "user=bob took 3400ms|1|20", "user=alice took 120ms|1|20"], Rows(events));
    }

    /// <summary>Without keys the joined query's one row joins every row; an inner join of no rows leaves none.</summary>
    [Fact]
    public async Task A_join_without_keys_joins_its_one_row_to_every_row()
    {
        var all = await PipelineAsync("| join (| stats count(*) as total) | stats count(*) as n by @Service, total | sort n desc");
        var share = await PipelineAsync("| stats count(*) as n by @Service | join (| stats count(*) as total) | eval share = n / total | sort n desc");
        var none = await PipelineAsync("| join inner (@Service = 'nope' | stats count(*) as total | where total > 0) | stats count(*) as n");
        var nulls = await PipelineAsync("| join (@Service = 'nope' | stats count(*) as total | where total > 0) | stats count(*) as n by total");

        Assert.Equal(["db|10|4", "api|10|3", "web|10|2", "null|10|1"], Rows(all));
        Assert.Equal(["db|4|10|0.4", "api|3|10|0.3", "web|2|10|0.2", "null|1|10|0.1"], Rows(share));
        Assert.Equal(["0"], Rows(none));
        Assert.Equal(["null|10"], Rows(nulls));
    }

    /// <summary>
    /// Numbers match by their text; a time key matches only a time, at the same instant: a time(...) column after stats,
    /// an event's @Timestamp before it.
    /// </summary>
    [Fact]
    public async Task Joins_match_numbers_and_times()
    {
        // Lengths of @Service: api and web 3 (five events), db 2 (four), none null.
        var numbers = await PipelineAsync(
            "| eval len = length(@Service) | join (| stats count(*) as same by length(@Service) as len) on len | stats count(*) as n by len, same | sort n desc");
        var status = await PipelineAsync(
            "| join (| stats count(*) as same by Http.Status as s) on s = Http.Status | stats count(*) as n by Http.Status, same");
        var hourly = await PipelineAsync(
            "| stats count(*) as n by time(1h) | join (@Level = 'Error' | stats count(*) as errors by time(1h)) on time(1h) | sort time(1h)");
        var warnings = await PipelineAsync(
            "| stats count(*) as n by time(1h) | join (@Level = 'Warning' | stats count(*) as w by time(1h)) on time(1h) | sort time(1h)");
        // Codes 42 (a number) and '42' are groups of their own there, of the same text: they join as one (Sol r1), so each
        // event matches one row (not 12 rows of 10 events).
        var sameText = await PipelineAsync("| join (| stats count(*) as c by Code) on Code | stats count(*) as n, sum(c) as total");
        // A time column that isn't a key joins as a time.
        var hours = await PipelineAsync(
            "| stats count(*) as n by time(1h) | join (| stats count(*) as all by time(1h) | fields time(1h), time(1h) as hour, all) on time(1h) | sort time(1h)");
        // Grouped by again: its buckets, of their width (Sol r2).
        var regrouped = await PipelineAsync(
            "| stats count(*) as n by time(1h) | join (| stats count(*) as all by time(1h) | fields time(1h), time(1h) as hour, all) on time(1h) | stats sum(n) as s by hour | sort hour");
        // Only the 11:00:00 and 12:00:00 events fall on an hour.
        var instants = await PipelineAsync(
            "| join inner (| stats count(*) as hour by time(1h)) on time(1h) = @Timestamp | fields @Message, hour");

        Assert.Equal(["3|5|5", "2|4|4", "null|null|1"], Rows(numbers));
        // In any order: the stores order JSON values as they will.
        Assert.Equal(["200|1|1", "500|1|1", "null|null|7", "x|1|1"], Rows(status).Order(StringComparer.Ordinal));
        Assert.Equal(["10:00|3|2", "11:00|2|1", "12:00|5|1"], Rows(hourly));
        Assert.Equal(["10:00|3|null", "11:00|2|null", "12:00|5|1"], Rows(warnings));
        Assert.Equal(["user=bob took 15ms|5", "user=carol took 7ms|2"], Rows(instants));
        Assert.Equal(["10|10"], Rows(sameText));
        Assert.Equal("time", hours.GetProperty("columns")[2].GetProperty("type").GetString());
        Assert.Equal(["10:00|3|10:00|3", "11:00|2|11:00|2", "12:00|5|12:00|5"], Rows(hours));
        Assert.Equal(["10:00|3", "11:00|2", "12:00|5"], Rows(regrouped));
        Assert.Equal("time(1h)", regrouped.GetProperty("columns")[0].GetProperty("of").GetString());
    }

    /// <summary>
    /// A joined query's own sort and limit (its first rows, not counted); a join in a part a later stats reads, before a
    /// limit; lookups of a joined field, and a join on a looked-up one (Opus r1).
    /// </summary>
    [Fact]
    public async Task Joins_combine_with_limits_later_stats_and_lookups()
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        foreach (var (name, csv) in new[] { ("join-teams", "service,team\napi,core\nweb,front\ndb,core\n"), ("join-sizes", "size,label\n3,three\n4,four\n") })
        {
            var put = await data.Client.PutAsync($"/api/lookup-tables/{name}", new StringContent(csv, System.Text.Encoding.UTF8, "text/csv"), Ct);
            put.EnsureSuccessStatusCode();
        }

        // Events per service: db 4, api 3, web 2, none 1; errors one each.
        var top = await PipelineAsync(
            "| join (| stats count(*) as c by @Service | sort c desc | limit 2) on @Service | stats count(*) as n by @Service, c | sort n desc");
        var later = await PipelineAsync(
            "| stats count(*) as n by @Service | join (@Level = 'Error' | stats count(*) as e by @Service) on @Service | sort n desc | limit 2 | stats sum(e) as errors");
        var sized = await PipelineAsync("| join (| stats count(*) as c by @Service) on @Service | lookup `join-sizes` on size = c | stats count(*) as n by label");
        var teams = await PipelineAsync(
            "| lookup `join-teams` on service = @Service | join (| eval t = if @Service = 'web' then 'front' else 'core' | stats count(*) as c by t) on t = team "
            + "| stats count(*) as n by team, c | sort n desc");

        Assert.Equal(["db|4|4", "api|3|3", "web|null|2", "null|null|1"], Rows(top));
        Assert.Equal(["2"], Rows(later));
        // In any order: two labels of 3 rows.
        Assert.Equal(["four|4", "null|3", "three|3"], Rows(sized).Order(StringComparer.Ordinal));
        Assert.Equal(["core|8|7", "front|2|2", "null|null|1"], Rows(teams));
    }

    /// <summary>The joined query reads what the query joining it reads: its range, and the selected signals.</summary>
    [Fact]
    public async Task A_joined_query_reads_the_same_range_and_signals()
    {
        var data = await Backend.DatasetAsync("pipelines", PipelineData);
        const string Query = "| stats count(*) as n | join (| stats count(*) as total, count(distinct @Service) as services)";
        var signal = await SignalTests.CreateAsync(data.Client, $"Api {Guid.NewGuid()}", "@Service = 'api'");

        var whole = await QueryAsync(new { query = Query });
        var ranged = await QueryAsync(new { query = Query, from = "2026-12-03T11:00:00Z", to = "2026-12-03T12:15:00Z" });
        var signalled = await QueryAsync(new { query = Query, signals = new[] { signal.Id } });

        Assert.Equal(["10|10|3"], Rows(whole));
        Assert.Equal(["4|4|3"], Rows(ranged));
        Assert.Equal(["3|3|1"], Rows(signalled));

        async Task<JsonElement> QueryAsync(object body)
        {
            var response = await data.Client.PostAsJsonAsync("/api/query", body, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }
    }

    /// <summary>
    /// A joined query of more than <see cref="TqlParser.MaxJoinRows"/> rows fails the query (400), never joins only some of
    /// them; one row fewer joins.
    /// </summary>
    [Fact]
    public async Task A_joined_query_over_the_row_cap_fails_the_query()
    {
        var data = await Backend.DatasetAsync("join-cap", [.. JoinCapBatches()]);

        var over = await data.Client.PostAsJsonAsync("/api/query", new { query = "| join (| stats count(*) as c by N) on N | stats count(*) as n by c" }, Ct);
        var under = await data.Client.PostAsJsonAsync(
            "/api/query", new { query = "N != 0 | join (N != 0 | stats count(*) as c by N) on N | stats count(*) as n by c" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
        var problem = await over.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(SqlTranslator.JoinRowsMessage, problem.GetProperty("detail").GetString());
        Assert.True(under.StatusCode == HttpStatusCode.OK, await under.Content.ReadAsStringAsync(Ct));
        Assert.Equal([$"1|{TqlParser.MaxJoinRows}"], Rows(await under.Content.ReadFromJsonAsync<JsonElement>(Ct)));
    }

    // MaxJoinRows + 1 events, each its own N (0 to MaxJoinRows), in two batches (embedded: a segment, then hot).
    private static IEnumerable<Batch> JoinCapBatches()
    {
        var t0 = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        const int Half = (TqlParser.MaxJoinRows / 2) + 1;
        foreach (var range in new[] { (From: 0, Count: Half), (From: Half, Count: TqlParser.MaxJoinRows + 1 - Half) })
        {
            yield return Enumerable.Range(range.From, range.Count).Select(i => new LogEvent
            {
                Id = Guid.NewGuid(),
                Timestamp = t0.AddMilliseconds(i),
                IngestedAt = t0,
                Level = LogLevels.Information,
                Message = "n",
                MessageTemplate = "n",
                TemplateHash = 1,
                Attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["N"] = JsonSerializer.SerializeToElement(i) },
                Resource = new Dictionary<string, string>(),
            }).ToArray();
        }
    }
}
