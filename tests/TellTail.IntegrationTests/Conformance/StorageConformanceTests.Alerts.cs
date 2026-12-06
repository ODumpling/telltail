using TellTail.Alerts;
using TellTail.Data.Alerts;

namespace TellTail.IntegrationTests;

/// <summary>Grouped alert rules: the groups each store returns, furthest past the threshold first, and the cap.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Over AggregateData: api a, b, d, f; web c, e; none g. Elapsed: api 100, 300, 200 (f none); web 50 ("slow"); none 400.
    // Status: api 200, 500, 200, 404; web 200, 500; none missing.
    [Theory]
    [InlineData("select count(*) group by @Service", ">", 10, "@Service = api: 4; @Service = web: 2; @Service = (none): 1", false)]
    [InlineData("select count(*) group by @Service", ">", 2, "@Service = api: 4; @Service = web: 2", true)]
    [InlineData("select count(*) group by @Service", "<=", 2, "@Service = (none): 1; @Service = web: 2", true)]
    [InlineData("select avg(Elapsed) group by @Service", ">=", 10, "@Service = (none): 400; @Service = api: 200; @Service = web: 50", false)]
    [InlineData("select avg(Elapsed) group by @Service", "<", 10, "@Service = web: 50; @Service = api: 200; @Service = (none): 400", false)]
    [InlineData("select max(Elapsed) where Status = 404 or @Service = 'web' group by @Service", ">", 10, "@Service = web: 50; @Service = api: none", false)]
    [InlineData("select max(Elapsed) where Status = 404 or @Service = 'web' group by @Service", "<", 10, "@Service = web: 50; @Service = api: none", false)]
    [InlineData("select count(*) where @Service = 'api' group by @Service, Status", ">", 1, "@Service = api, Status = 200: 2", true)]
    public async Task Grouped_alert_queries_return_each_group_furthest_past_the_threshold_first(
        string query, string op, int cap, string expected, bool capped)
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        var parsed = AlertQuery.Parse(query);
        var result = await AlertEvaluator.GroupsAsync(
            data.Query, parsed, AlertCondition.Parse(op)!.Value, cap, AlertsFrom, AlertsFrom.AddDays(1), AlertsFrom.AddDays(1), Ct);

        Assert.Equal(expected, string.Join("; ", result.Groups.Select(g => $"{g.Key.Name}: {(g.Value is { } v ? v.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")}")));
        Assert.Equal(capped, result.Capped);
    }

    [Fact]
    public async Task Grouped_alert_keys_are_the_same_json_and_ids_on_every_store()
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        var result = await AlertEvaluator.GroupsAsync(
            data.Query, AlertQuery.Parse("select count(*) group by @Service, Status"), AlertOperator.GreaterThan, 10, AlertsFrom, AlertsFrom.AddDays(1), AlertsFrom.AddDays(1), Ct);

        // The most first; the rest tie at 1 (their order is by key, which stores may sort differently for JSON values).
        Assert.Equal("@Service = api, Status = 200", result.Groups[0].Key.Name);
        Assert.Equal(
            [
                """{"@Service":"api","Status":404}""", """{"@Service":"api","Status":500}""", """{"@Service":"web","Status":200}""",
                """{"@Service":"web","Status":500}""", """{"@Service":null,"Status":null}""",
            ],
            result.Groups.Skip(1).Select(g => g.Key.Values).Order(StringComparer.Ordinal));
        Assert.Equal(
            AlertGroupKey.From([("@Service", System.Text.Json.JsonSerializer.SerializeToElement("api")), ("Status", System.Text.Json.JsonSerializer.SerializeToElement(200))]).Id,
            result.Groups[0].Key.Id);
        Assert.Equal(6, result.Groups.Select(g => g.Key.Id).Distinct().Count());
    }

    private static readonly DateTimeOffset AlertsFrom = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
}
