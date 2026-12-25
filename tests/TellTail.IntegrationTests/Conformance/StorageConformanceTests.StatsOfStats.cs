using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>POST /api/query</c>: piped queries of more than one <c>stats</c> stage, each grouping the rows of the one before,
/// over the pipeline events (api: 3, web: 2, db: 4, none: 1; at 10:00 three, 11:00 two, 12:00 five).
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    /// <summary>The issue's example: the services busy in more than one hour, and how busy at their peak.</summary>
    [Fact]
    public async Task Stats_of_stats_count_the_groups_of_groups()
    {
        var busy = await PipelineAsync("| stats count(*) as n by @Service, time(1h) | stats count(*) as busy_hours, max(n) as peak by @Service | where busy_hours > 1");
        var filtered = await PipelineAsync("| stats count(*) as n by @Service, time(1h) | where n > 1 | stats count(*) as busy_hours by @Service");

        Assert.Equal(
            """[{"name":"@Service","type":"string","kind":"group"},{"name":"busy_hours","type":"number","kind":"aggregate","of":"count(*)"},{"name":"peak","type":"number","kind":"aggregate","of":"max(n)"}]""",
            busy.GetProperty("columns").GetRawText());
        Assert.Equal(["api|2|2", "db|2|3", "web|2|1"], Rows(busy));
        Assert.Equal(["api|1", "db|1"], Rows(filtered));
    }

    /// <summary>Aggregates of a previous column, by its name or its text; a global stats over no rows gives one row.</summary>
    [Fact]
    public async Task Stats_of_stats_aggregate_the_columns_before()
    {
        var mean = await PipelineAsync("| stats count(*) as n by @Service | stats avg(n) as mean, sum(n) as total, count(*) as services, min(n), percentile(n, 50)");
        var byText = await PipelineAsync("| stats count(*) by @Service | stats max(count(*)), sum(count(*) * 2) | eval top = max(count(*))");
        var none = await PipelineAsync("| stats count(*) as n by @Service | where n > 100 | stats count(*), sum(n), max(n), count(distinct n)");

        // A key kept from the stats before, named by its text two stats on, is the same column as one named with as.
        var keptByText = await PipelineAsync(
            "| stats count(distinct @Level) by @Service | stats count(*) as services by count(distinct @Level) | where count(distinct @Level) > 0 | stats sum(services), max(count(distinct @Level))");
        var keptByName = await PipelineAsync(
            "| stats count(distinct @Level) as d by @Service | stats count(*) as services by d | where d > 0 | stats sum(services), max(d)");

        Assert.Equal(["2.5|10|4|1|2.5"], Rows(mean));
        Assert.Equal(["4|20|4"], Rows(byText));
        Assert.Equal(["0|null|null|0"], Rows(none));
        Assert.Single(Rows(keptByText));
        Assert.Equal(Rows(keptByName), Rows(keptByText));
    }

    /// <summary>
    /// A limit before a later stats keeps that part's first rows in its order (its sort, then its default order), so rows
    /// tied on the sort are the same on every store.
    /// </summary>
    [Fact]
    public async Task A_limit_before_a_later_stats_keeps_the_same_rows_on_every_store()
    {
        var top = await PipelineAsync("| stats count(*) as n by @Service | sort n desc | limit 2 | stats sum(n) as top2, count(*)");
        var tied = await PipelineAsync("| stats count(*) as n by @Level, time(1h) | sort n | limit 3 | stats count(*) as rows, sum(n) by @Level");
        var unsorted = await PipelineAsync("| stats count(*) as n by @Service | sort n | stats count(*)");

        Assert.Equal(["7|2"], Rows(top));
        Assert.Equal(["Information|2|2", "Error|1|1"], Rows(tied));
        Assert.Equal(["4"], Rows(unsorted));
    }

    /// <summary>time(w) of a later stats buckets the time column before again, in whole buckets of it.</summary>
    [Fact]
    public async Task A_later_stats_buckets_the_time_column_again()
    {
        var daily = await PipelineAsync("| stats count(*) as n by time(1h) | stats max(n) as peak, sum(n) as total, count(*) as hours by time(1d)");
        var twoHours = await PipelineAsync("| stats count(*) as n by time(1h) as t, @Service | stats sum(n) by time(2h) | sort time(2h) desc");
        var kept = await PipelineAsync("| stats count(*) as n by time(1h) as t, @Service | stats sum(n) as total by t");

        Assert.Equal(
            """[{"name":"time(1d)","type":"time","kind":"group"},{"name":"peak","type":"number","kind":"aggregate","of":"max(n)"},{"name":"total","type":"number","kind":"aggregate","of":"sum(n)"},{"name":"hours","type":"number","kind":"aggregate","of":"count(*)"}]""",
            daily.GetProperty("columns").GetRawText());
        var day = daily.GetProperty("rows")[0];
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.Parse(day[0].GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(["00:00|5|10|3"], Rows(daily));
        Assert.Equal(["12:00|5", "10:00|5"], Rows(twoHours));
        Assert.Equal("""{"name":"t","type":"time","kind":"group","of":"time(1h)"}""", kept.GetProperty("columns")[0].GetRawText());
        Assert.Equal(["10:00|3", "11:00|2", "12:00|5"], Rows(kept));
    }

    /// <summary>A key of an attribute's JSON, of the level, or of a large integer keeps what it holds in a later stats.</summary>
    [Fact]
    public async Task Keys_of_a_later_stats_keep_what_they_hold()
    {
        var statuses = await PipelineAsync("| stats count(*) as n by Http.Status, @Service | stats sum(n) as total, count(*) as groups by Http.Status | sort Http.Status desc");
        var levels = await PipelineAsync("| stats count(*) as n by @Level, @Service | stats sum(n) as total by @Level | where @Level >= 'Warning'");
        var negatives = await PipelineAsync("| stats count(*) as n by Neg | stats sum(n) by Neg | where Neg != null | sort Neg desc");
        var exact = await PipelineAsync("| stats count(*) as n by Big | stats sum(n) by Big | where Big = 9007199254740993");
        var before = await PipelineAsync("Big = 9007199254740993 | stats count(*) by Big");
        var numbers = await PipelineAsync("| stats count(*) by Http.Status | stats max(Http.Status), sum(Http.Status), avg(Http.Status), count(Http.Status), count(*)");

        Assert.Equal("json", statuses.GetProperty("columns")[0].GetProperty("type").GetString());
        Assert.Equal(["500|1|1", "200|1|1", "x|1|1", "null|7|4"], Rows(statuses));
        Assert.Equal(["Error|4", "Warning|1"], Rows(levels));

        // Opus r2: number aggregates of a JSON column read its numbers only (200 and 500, not 'x'); count counts every value.
        Assert.Equal(["500|700|350|3|4"], Rows(numbers));
        Assert.Equal(["-9007199254740992|1", "-9007199254740993|1"], Rows(negatives));
        Assert.Equal(Rows(before), Rows(exact));
        Assert.Single(Rows(exact));
        Assert.Equal(JsonValueKind.Number, exact.GetProperty("rows")[0][0].ValueKind);
    }
}
