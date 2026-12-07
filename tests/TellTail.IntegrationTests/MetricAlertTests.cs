using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Data.Alerts;
using TellTail.Core.Metrics;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>Metric queries in alert rules (ungrouped and grouped) and dashboard panels. The scheduler is off: the test is the clock.</summary>
public sealed class MetricAlertTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(AlertTests.Settings());

    private WebhookReceiver _receiver = null!;
    private HttpClient _client = null!;
    private int _hook;

    public async ValueTask InitializeAsync()
    {
        _receiver = await WebhookReceiver.StartAsync();
        _client = _server.CreateAuthenticatedClient();
        _hook = await AlertTests.CreateChannel(_client, "Hook", "webhook", _receiver.Url + "/hook");
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private AlertRunner Runner => _server.Services.GetRequiredService<AlertRunner>();

    private object Rule(string query, double threshold, int[]? signals = null) => new
    {
        title = "Requests",
        query,
        @operator = ">",
        threshold,
        window = "1m",
        interval = "10s",
        suppressFor = "5m",
        channelIds = new[] { _hook },
        signalIds = signals ?? [],
    };

    [Fact]
    public async Task A_grouped_metric_rule_fires_per_group_and_names_the_value()
    {
        await AppendAsync(
            Requests("/a", -50, 10), Requests("/a", -20, 100),
            Requests("/b", -50, 0), Requests("/b", -20, 10));
        var response = await _client.PostAsJsonAsync("/api/alerts", Rule("metric increase(requests) group by route", 50), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        await Runner.EvaluateAsync(id, T0, Ct);

        var fired = Assert.Single(_receiver.Deliveries).Json;
        Assert.Equal("[FIRING] Requests — route = /a: increase(requests) = 90 (increase(requests) > 50 in 1m)", fired.GetProperty("text").GetString());
        Assert.Equal("""{"route":"/a"}""", fired.GetProperty("group").GetProperty("values").GetRawText());
        var groups = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/groups", Ct);
        Assert.Equal(
            [("route = /a", "firing", 90.0), ("route = /b", "ok", 10.0)],
            groups.EnumerateArray().Select(g => (g.GetProperty("name").GetString(), g.GetProperty("status").GetString(), g.GetProperty("lastValue").GetDouble()))
                .OrderBy(g => g.Item1));
    }

    [Fact]
    public async Task An_ungrouped_metric_rule_has_one_value_and_none_without_data()
    {
        await AppendAsync(Requests("/a", -50, 10), Requests("/a", -20, 100));
        var response = await _client.PostAsJsonAsync("/api/alerts", Rule("metric last(requests) where route = '/a'", 99), Ct);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal("[FIRING] Requests: last(requests) = 100 (last(requests) > 99 in 1m)", Assert.Single(_receiver.Deliveries).Json.GetProperty("text").GetString());

        await Runner.EvaluateAsync(id, T0.AddMinutes(5), Ct);
        var rule = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Equal("ok", rule.GetProperty("state").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, rule.GetProperty("state").GetProperty("lastValue").ValueKind);
    }

    [Theory]
    [InlineData("metric rate(requests) group by time(1m)", "query", "Alert queries can't group by time(); the rule's window is the time range.")]
    [InlineData("metric percentile(requests)", "query", "Unexpected ')'. percentile() takes a metric and a percentile, such as percentile(http.server.request.duration, 95).")]
    public async Task Invalid_metric_rules_are_refused(string query, string field, string message)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", Rule(query, 1), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(message, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty(field)[0].GetString());
    }

    [Fact]
    public async Task A_metric_rule_cant_have_signals()
    {
        var signal = await _client.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'" }, Ct);
        signal.EnsureSuccessStatusCode();
        var signalId = (await signal.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        var response = await _client.PostAsJsonAsync("/api/alerts", Rule("metric avg(cpu)", 1, [signalId]), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(AlertQuery.MetricSignalsError, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("signalIds")[0].GetString());
    }

    [Fact]
    public void The_link_opens_the_metrics_explorer_narrowed_to_the_group()
    {
        var group = AlertGroupKey.From(
            [new ResultColumn("route", ColumnType.String, ColumnKind.Group), new ResultColumn("increase(requests)", ColumnType.Number, ColumnKind.Aggregate)],
            ["/a", 90.0]);

        var link = AlertMessage.MetricsLink("https://logs.example.com/", "metric increase(requests) where @Service = 'api' group by route", T0.AddMinutes(-1), T0, group);

        Assert.Equal(
            "https://logs.example.com/metrics?query="
            + Uri.EscapeDataString("metric increase(requests) where (@Service = 'api') and route = '/a' group by route")
            + "&from=2026-12-03T11%3A59%3A00Z&to=2026-12-03T12%3A00%3A00Z",
            link);
        Assert.Null(AlertMessage.MetricsLink(null, "metric avg(cpu)", T0, T0));
    }

    [Fact]
    public async Task Dashboard_panels_take_metric_queries()
    {
        object Board(string query) => new { title = "Metrics", panels = new[] { new { title = "Rate", query, visualization = "chart", width = 6, height = 2 } } };

        Assert.Equal(HttpStatusCode.Created, (await _client.PostAsJsonAsync("/api/dashboards", Board("metric rate(requests) group by time(1m), route"), Ct)).StatusCode);

        var invalid = await _client.PostAsJsonAsync("/api/dashboards", Board("metric rate(requests) order by route"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("Metric queries end after group by", await invalid.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("metric rate(requests) group by route", 3.0)]
    [InlineData("metric increase(requests) group by route", 3.0)]
    [InlineData("metric max(requests) group by route", 2.0)]
    public async Task Rows_of_one_alert_group_are_merged(string tql, double expected)
    {
        // Two rows a store returned for the same group (route /a): rates over one range add up like increases.
        var query = AlertQuery.ParseMetric(tql);

        var result = await AlertEvaluator.MetricGroupsAsync(
            new TwoRows(), query, AlertOperator.GreaterThan, 10, T0.AddMinutes(-1), T0, T0, Ct);

        Assert.Equal(expected, Assert.Single(result.Groups).Value);
    }

    private sealed class TwoRows : IMetricQuery
    {
        public Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MetricInfo>>([new(query.Name!, MetricType.Sum, null, null, MetricTemporalities.Cumulative, true, 2, T0)]);

        public Task<MetricAttributes> ListMetricAttributesAsync(
            string name, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Core.Events.AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Core.Events.AggregateResult(aggregation.Query.Columns, [["/a", 1.0], ["/a", 2.0]], false));
    }

    private Task AppendAsync(params MetricPoint[] points) =>
        _server.Services.GetRequiredService<IMetricStore>().AppendAsync(points, Ct);

    private static MetricPoint Requests(string route, int seconds, double value) => new()
    {
        Name = "requests",
        Type = MetricType.Sum,
        Temporality = MetricTemporalities.Cumulative,
        Monotonic = true,
        Timestamp = T0.AddSeconds(seconds),
        StartTime = T0.AddHours(-1),
        Value = value,
        Attributes = new Dictionary<string, JsonElement> { ["route"] = JsonSerializer.SerializeToElement(route) },
        IngestedAt = T0,
    };
}
