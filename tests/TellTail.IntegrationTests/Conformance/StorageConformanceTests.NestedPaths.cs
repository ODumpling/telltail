using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query;
using static TellTail.IntegrationTests.FilterCases;

namespace TellTail.IntegrationTests;

/// <summary>
/// Nested attribute paths, which the embedded store shreds into typed columns in some segments and not others, beside
/// top-level keys that contain a dot (#213).
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    [Theory]
    [MemberData(nameof(NestedPathFilters), MemberType = typeof(FilterCases))]
    public async Task Nested_path_filters_match_the_live_tail_predicate(string filter, string[] expected)
    {
        var data = await NestedPathsAsync();
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);
        var counted = await data.Query.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate($"select count(*) where {filter}") }, Ct);

        Assert.Equal(expected, NestedPathLabels(stored));
        Assert.Equal((double)expected.Length, Assert.Single(counted.Rows)[0]);
        Assert.Equal(expected, NestedPathLabels(NestedPathEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    [Theory]
    // Numeric aggregates over a nested number (443.0 and 443 alike; "443" and other types skipped, but counted by count()).
    [InlineData(
        "select count(*), sum(Client.Port), min(Client.Port), max(Client.Port), count(Client.Port), count(distinct Client.Ip) where Client.Ip like '10.0.0.%'",
        "[[9,1409,80,443,5,5]]")]
    [InlineData("select sum(Client.Port), avg(Client.Port), count(*) where Client.Port > 100", "[[9852,1970.4,5]]")]
    [InlineData("select count(*), sum(Elapsed), avg(Client.Geo.Zone.Id), percentile(Client.Geo.Zone.Id, 100) where Client.Geo.Zone.Id = 7", "[[3,90,7,7]]")]
    [InlineData("select count(*), sum(Elapsed) where `Client.Ip` = '10.0.0.1' or `Client.Ip` = '10.0.0.2'", "[[2,40]]")]
    [InlineData("select count(*), sum(Elapsed) where Client.Ip = '10.0.0.1' or Client.Ip = '10.0.0.2'", "[[6,140]]")]
    [InlineData("select sum(Client.Port * 2), max(Client.Geo.Zone.Id - 1), count(distinct `Client.Ip`)", "[[19864,7,5]]")]
    public async Task Aggregates_nested_paths(string query, string rows)
    {
        var data = await NestedPathsAsync();

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(rows, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Groups_by_a_nested_path_apart_from_a_dotted_key()
    {
        var data = await NestedPathsAsync();

        async Task<string[]> GroupsAsync(string query)
        {
            var response = await data.Client.PostAsJsonAsync("/api/query", new { query }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var rows = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray();
            return [.. rows.Select(row => string.Join('|', row.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? "null" : v.ToString()))).Order(StringComparer.Ordinal)];
        }

        Assert.Equal(["Bergen|1", "Oslo|3", "null|11"], await GroupsAsync("select count(*) group by Client.Geo.City"));
        Assert.Equal(
            ["10.0.0.1|1", "10.0.0.2|1", "dotted-a|1", "dotted-b|1", "dotted-c|2", "null|9"],
            await GroupsAsync("select count(*) group by `Client.Ip`"));
        Assert.Equal(["0|2", "3|4"], await GroupsAsync("select count(*) where Client.Port >= 80 group by Client.Port % 4"));
    }

    private Task<Dataset> NestedPathsAsync() => Backend.DatasetAsync("nested-paths", [.. NestedPathBatches.Select(b => (Batch)b)]);

    private static string[] NestedPathLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(NestedPathEvents, x => x.Id == e.Id)).Order().Select(i => $"n{i + 1}")];
}
