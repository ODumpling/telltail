using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
using TellTail.Core.Metrics;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Metrics under access policies (#399) over HTTP: served through a row filter on what is fixed per series (service,
/// environment, resource attributes) without the series carrying a hidden name, refused for any other filter. How the
/// stores apply it is in <see cref="StorageConformanceTests{TBackend}"/> (MetricAccess), on every store.
/// </summary>
public sealed partial class AccessControlTests
{
    /// <summary>
    /// Metrics are read through a row filter only when it reads what is fixed for a whole series
    /// (<see cref="AccessScope.SeriesFilter"/>): of the built-in properties, only the service and environment (not the
    /// timestamp: a cumulative point holds what happened before it); resource attributes; every policy's filter.
    /// </summary>
    [Fact]
    public void Only_a_filter_on_what_is_fixed_per_series_can_be_applied_to_metrics()
    {
        AccessScope Of(params string[] filters) => AccessScope.Of([.. filters.Select((f, i) => new AccessRule(i + 1, $"P{i}", f, []))]);
        var allowed = new[] { BuiltIn.Service, BuiltIn.Environment };
        var applied = 0;
        foreach (var field in Enum.GetValues<BuiltIn>())
        {
            var scope = Of($"has(@{field})");
            if (scope.Problem is not null)
            {
                continue;
            }

            applied++;
            Assert.True((scope.SeriesFilter is not null) == allowed.Contains(field), $"@{field}");
            Assert.Equal(scope.SeriesFilter is null, !scope.Permits(AccessNeed.Series, []));
        }

        Assert.True(applied >= 6, $"{applied} built-ins could be filtered on");
        Assert.NotNull(Of("@Resource.cloud.region = 'eu' and @Service in ['a', 'b']", "lower(@Environment) = 'prod' or has(@Resource.k8s.pod)").SeriesFilter);
        Assert.Null(Of("@Service = 'a'", "Tenant = 'a'").SeriesFilter);
        Assert.Null(Of("@Service = 'a' or @Message like 'x%'").SeriesFilter);
        Assert.Null(Of("'secret'").SeriesFilter);
        Assert.Null(Of("@Service = 'a' and hour_of_day(@Timestamp) < 12").SeriesFilter);
        Assert.Null(Of("@Service = 'a' and @Timestamp >= '2026-01-01T00:00:00Z'").SeriesFilter);
        Assert.False(Of("@Service = 'a'", "Tenant = 'a'").Permits(AccessNeed.Series, []));
        Assert.Throws<AccessDeniedException>(() => Of("Tenant = 'a'").RestrictMetrics(null));

        // Only hiding attributes: metrics are read without the series that carry them.
        var hiding = AccessScope.Of([new AccessRule(1, "No emails", null, ["Email", "@Resource.host.name"])]);
        Assert.Null(hiding.SeriesFilter);
        Assert.True(hiding.Permits(AccessNeed.Series, []));
        Assert.Equal("(((not has(Email)) and (typeof(Email) = null)) and (not has(@Resource.host.name)))", hiding.RestrictMetrics(null)!.ToString());
        // A policy that can't be applied reads nothing.
        Assert.False(AccessScope.Refused("Sign in again.").Permits(AccessNeed.Series, []));
    }

    [Fact]
    public async Task Metrics_are_read_through_a_filter_on_the_series_without_hidden_series()
    {
        await AppendMetricsAsync();
        await PolicyAsync(new { name = "API", filter = "@Service = 'api'", hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Viewer, Role.Editor } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var state = await viewer.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        Assert.DoesNotContain("metrics", state.GetProperty("user").GetProperty("access").GetProperty("refused").EnumerateArray().Select(r => r.GetString()));

        // Listed from the allowed series only: web's own metric isn't, nor are the points of api's series with an email.
        var listed = await viewer.GetFromJsonAsync<JsonElement>($"/api/metrics?{Range}", Ct);
        Assert.Equal(["cpu 1"], listed.GetProperty("metrics").EnumerateArray().Select(m => $"{m.GetProperty("name").GetString()} {m.GetProperty("points").GetInt64()}"));
        var attributes = await viewer.GetFromJsonAsync<JsonElement>($"/api/metrics/attributes?name=cpu&{Range}", Ct);
        Assert.Equal(["host"], attributes.GetProperty("attributes").EnumerateArray().Select(a => a.GetString()));

        // Queries count the allowed series only, whatever the caller's own filter says.
        Assert.Equal("[[2]]", await MetricRowsAsync(viewer, "metric sum(cpu)"));
        Assert.Equal("[[2]]", await MetricRowsAsync(viewer, "metric sum(cpu) where @Service = 'web' or host = 'a'"));
        Assert.Equal("[[\"api\",2]]", await MetricRowsAsync(viewer, "metric sum(cpu) group by @Service"));
        Assert.Equal("[[152]]", await MetricRowsAsync(_admin, "metric sum(cpu)"));
        Assert.Equal("[]", await MetricRowsAsync(viewer, "metric sum('web.only')"));

        // Reading a hidden name is a 400 saying so.
        var hidden = await viewer.PostAsJsonAsync("/api/query", new { query = "metric sum(cpu) group by Email", from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, hidden.StatusCode);
        Assert.Contains("Email is hidden from you by an access policy", await hidden.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // A metric alert rule an Editor under the policy saves reads what they may.
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var rule = new { title = "CPU", query = "metric sum(cpu)", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() };
        var id = await CreateAlertAsync(editor, rule);
        await _server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0.AddSeconds(30), Ct);
        Assert.Equal(2, (await AlertStateAsync(_admin, id)).GetProperty("lastValue").GetDouble());
        await AssertAlertRefusedAsync(editor, rule with { query = "metric sum(cpu) where has(Email)" }, "Email is hidden from you by an access policy");
    }

    [Fact]
    public async Task Metrics_stay_refused_to_a_filter_on_more_than_the_series()
    {
        await AppendMetricsAsync();
        await PolicyAsync(new { name = "Mornings", filter = "@Service = 'api' and hour_of_day(@Timestamp) < 12", roles = new[] { Role.Viewer, Role.Editor } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var state = await viewer.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        Assert.Contains("metrics", state.GetProperty("user").GetProperty("access").GetProperty("refused").EnumerateArray().Select(r => r.GetString()));
        foreach (var path in new[] { $"/api/metrics?{Range}", $"/api/metrics/attributes?name=cpu&{Range}" })
        {
            var response = await viewer.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(AccessControl.DeniedCode, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        }

        var query = await viewer.PostAsJsonAsync("/api/query", new { query = "metric sum(cpu)", from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, query.StatusCode);
        var rule = new { title = "CPU", query = "metric sum(cpu)", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() };
        await AssertAlertRefusedAsync(_server.CreateAuthenticatedClient(Role.Editor), rule, AlertRuleService.MetricsDenied);
    }

    // Council r3: a rule saved while its user could read metrics, whose policy then keeps them from them: its chart is
    // refused, not answered from the stored baselines with an empty or pending chart.
    [Fact]
    public async Task A_metric_anomaly_chart_is_refused_once_a_policy_keeps_metrics_from_its_user()
    {
        await AppendMetricsAsync();
        var policy = await PolicyAsync(new { name = "API", filter = "@Service = 'api'", roles = new[] { Role.Viewer, Role.Editor } });
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var id = await CreateAlertAsync(editor, new
        {
            title = "CPU",
            query = "metric sum(cpu)",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            channelIds = Array.Empty<int>(),
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "1d" },
        });
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync($"/api/alerts/{id}/anomaly", Ct)).StatusCode);

        var updated = await _admin.PutAsJsonAsync(
            $"/api/access-policies/{policy}",
            new { name = "API", filter = "@Service = 'api' and hour_of_day(@Timestamp) < 12", roles = new[] { Role.Viewer, Role.Editor }, version = 1 },
            Ct);
        Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync(Ct));

        var chart = await editor.GetAsync($"/api/alerts/{id}/anomaly", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, chart.StatusCode);
        Assert.Equal(AccessControl.DeniedCode, (await chart.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }

    // Council r5: a metric anomaly rule learns its baseline, and charts its groups and values, from the allowed series only.
    [Fact]
    public async Task A_metric_anomaly_baseline_and_chart_hold_only_the_allowed_series()
    {
        // A week and a day of one point an hour: api 1, api with an Email 50, web 3.
        var end = AnomalyHistory.Floor(DateTimeOffset.UtcNow, TimeSpan.FromHours(1)).AddHours(-1);
        MetricPoint Cpu(DateTimeOffset at, string service, double value, params (string Key, string Value)[] attributes) => new()
        {
            Name = "cpu",
            Type = MetricType.Gauge,
            Timestamp = at,
            Value = value,
            Service = service,
            Resource = new Dictionary<string, string> { ["service.name"] = service },
            Attributes = attributes.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)),
            IngestedAt = at,
        };
        await _server.Services.GetRequiredService<IMetricStore>().AppendAsync(
            [.. Enumerable.Range(1, 8 * 24).Select(h => end.AddHours(-h).AddMinutes(1)).SelectMany(at => new[]
            {
                Cpu(at, "api", 1, ("host", "a")),
                Cpu(at, "api", 50, ("host", "a"), ("Email", "a@example.com")),
                Cpu(at, "web", 3, ("host", "b")),
            })],
            Ct);
        await PolicyAsync(new { name = "API", filter = "@Service = 'api'", hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Editor } });
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        object Rule(string title) => new
        {
            title,
            query = "metric sum(cpu) group by @Service",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            channelIds = Array.Empty<int>(),
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "1d" },
        };
        var eds = await CreateAlertAsync(editor, Rule("Ed's"));
        var admins = await CreateAlertAsync(_admin, Rule("Admin's"));
        foreach (var id in new[] { eds, admins })
        {
            using var scope = _server.Services.CreateScope();
            Assert.True(await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(id, end, Ct));
        }

        async Task<(List<string?> Groups, List<double> Values, List<double> Expected)> ChartAsync(HttpClient client, int id)
        {
            var chart = await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/anomaly?days=3", Ct);
            List<double> Distinct(string series) =>
            [
                .. chart.GetProperty("points").GetProperty(series).EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.Number && v.GetDouble() > 0).Select(v => Math.Round(v.GetDouble(), 6)).Distinct(),
            ];
            return ([.. chart.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetString())], Distinct("values"), Distinct("expected"));
        }

        var ed = await ChartAsync(editor, eds);
        Assert.Equal(["@Service = api"], ed.Groups);
        Assert.Equal([1], ed.Values);
        Assert.Equal([1], ed.Expected);
        // Read as the Admin, the same series: what the Admin's own rule reads isn't.
        var admin = await ChartAsync(_admin, admins);
        Assert.Equal(["@Service = api", "@Service = web"], admin.Groups);
        Assert.Equal([51], admin.Values);
    }

    // Council r4: an event rule's chart too, once its user's policy hides an attribute its query reads: a 400 naming it.
    [Fact]
    public async Task An_event_anomaly_chart_is_refused_once_a_policy_hides_what_it_reads()
    {
        var policy = await PolicyAsync(new { name = "No owners", hiddenAttributes = new[] { "Owner" }, roles = new[] { Role.Editor } });
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var id = await CreateAlertAsync(editor, new
        {
            title = "Tenant a",
            query = "select count(*) where Tenant = 'a'",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            channelIds = Array.Empty<int>(),
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "1d" },
        });
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync($"/api/alerts/{id}/anomaly", Ct)).StatusCode);

        var updated = await _admin.PutAsJsonAsync(
            $"/api/access-policies/{policy}", new { name = "No owners", hiddenAttributes = new[] { "Owner", "Tenant" }, roles = new[] { Role.Editor }, version = 1 }, Ct);
        Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync(Ct));

        var chart = await editor.GetAsync($"/api/alerts/{id}/anomaly", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, chart.StatusCode);
        Assert.Contains("Tenant is hidden from you by an access policy", await chart.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private static async Task<string> MetricRowsAsync(HttpClient client, string query)
    {
        var response = await client.PostAsJsonAsync("/api/query", new { query, from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText();
    }

    // cpu: api 2 (host a), api with an Email 50, web 100; web.only: web.
    private async Task AppendMetricsAsync()
    {
        MetricPoint Gauge(string name, string service, double value, params (string Key, string Value)[] attributes) => new()
        {
            Name = name,
            Type = MetricType.Gauge,
            Timestamp = T0,
            Value = value,
            Service = service,
            Resource = new Dictionary<string, string> { ["service.name"] = service },
            Attributes = attributes.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)),
            IngestedAt = T0,
        };

        await _server.Services.GetRequiredService<IMetricStore>().AppendAsync(
        [
            Gauge("cpu", "api", 2, ("host", "a")),
            Gauge("cpu", "api", 50, ("host", "a"), ("Email", "a@example.com")),
            Gauge("cpu", "web", 100, ("host", "b")),
            Gauge("web.only", "web", 1),
        ], Ct);
    }
}
