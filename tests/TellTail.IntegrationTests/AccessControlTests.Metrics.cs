using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
using TellTail.Core.Metrics;
using TellTail.Data;
using TellTail.Data.Audit;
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

    // Council r1 (Sol), #428: a metric anomaly rule of a user whose policy has only a metric filter learns its baseline, and
    // charts its groups and values, from that filter's series only.
    [Fact]
    public async Task A_metric_anomaly_baseline_and_chart_hold_only_the_metric_filters_series()
    {
        var end = AnomalyHistory.Floor(DateTimeOffset.UtcNow, TimeSpan.FromHours(1)).AddHours(-1);
        MetricPoint Cpu(DateTimeOffset at, string tenant, double value) => new()
        {
            Name = "cpu",
            Type = MetricType.Gauge,
            Timestamp = at,
            Value = value,
            Service = "api",
            Resource = new Dictionary<string, string> { ["service.name"] = "api" },
            Attributes = new Dictionary<string, JsonElement> { ["tenant"] = JsonSerializer.SerializeToElement(tenant) },
            IngestedAt = at,
        };
        await _server.Services.GetRequiredService<IMetricStore>().AppendAsync(
            [.. Enumerable.Range(1, 8 * 24).Select(h => end.AddHours(-h).AddMinutes(1)).SelectMany(at => new[] { Cpu(at, "a", 1), Cpu(at, "b", 50) })],
            Ct);
        await PolicyAsync(new { name = "Tenant a", metricFilter = "tenant = 'a'", roles = new[] { Role.Editor } });
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var id = await CreateAlertAsync(editor, new
        {
            title = "CPU",
            query = "metric sum(cpu) group by tenant",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            channelIds = Array.Empty<int>(),
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "1d" },
        });
        using (var scope = _server.Services.CreateScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(id, end, Ct));
        }

        var chart = await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/anomaly?days=3", Ct);
        Assert.Equal(["tenant = a"], chart.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetString()));
        List<double> Distinct(string series) =>
        [
            .. chart.GetProperty("points").GetProperty(series).EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.Number && v.GetDouble() > 0).Select(v => Math.Round(v.GetDouble(), 6)).Distinct(),
        ];
        Assert.Equal([1], Distinct("values"));
        Assert.Equal([1], Distinct("expected"));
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

    /// <summary>
    /// A metric filter (#428) reads only what is fixed for a whole series (attributes, <c>@Name</c>, <c>@Service</c>,
    /// <c>@Environment</c>, resource attributes), never the time, and alone decides what its policy lets through of
    /// metrics; policies AND, and one with a filter on more than the series and no metric filter refuses them.
    /// </summary>
    [Fact]
    public void A_metric_filter_reads_only_what_is_fixed_per_series_and_replaces_the_filter_for_metrics()
    {
        foreach (var allowed in new[]
        {
            "tenant = 'a'", "`http.route` like '/api/%'", "@Name like 'http.%'", "@Service = 'api' and @Environment = 'prod'",
            "has(@Resource.k8s.pod) or tenant in ['a', 'b'] or lower(tenant) = 'c'", "typeof(code) = 'number' and code >= 500", "tags[?] = 'a'",
        })
        {
            Assert.NotNull(AccessScope.ParseMetricFilter(allowed));
        }

        // The time (#433), as each data point's whole interval can be tested against it.
        foreach (var time in new[]
        {
            "@Timestamp >= '2026-01-01T00:00:00Z'", "hour_of_day(@Timestamp) < 12", "tenant = 'a' or day_of_week(@Timestamp) = 1",
            "not (@Timestamp in ['2026-01-01T00:00:00Z', '2026-01-02T00:00:00Z']) and @Timestamp != '2026-01-03T00:00:00Z'",
            "(if hour_of_day(@Timestamp) < 12 then tenant else 'x') = 'a'", "tags[?] = 'a' and (day_of_week(@Timestamp) = 1 or day_of_week(@Timestamp) >= 5)",
            "@Timestamp <= '2026-01-01T00:00:00.000001000Z'", "@Timestamp > '1900-01-01T00:00:00Z' and @Timestamp < '2261-12-31T00:00:00Z'",
        })
        {
            Assert.True(IntervalConditions.ReadsTime(AccessScope.ParseMetricFilter(time)), time);
        }

        // Any other read of the time is refused where it is.
        foreach (var (time, at) in new[]
        {
            ("(if @Timestamp >= '2026-01-01T00:00:00Z' then 1 else 0) = 1", 4),
            ("tenant = 'a' and @Timestamp = null", 17),
            ("not (tenant = 'a' or (if @Timestamp > '2026-01-01T00:00:00Z' then 'b' else 'c') = tenant)", 25),
        })
        {
            var refused = Assert.Throws<TqlException>(() => AccessScope.ParseMetricFilter(time));
            Assert.Equal(IntervalConditions.Refused, refused.Message);
            Assert.Equal(at, refused.Span.Start);
        }

        // A time finer than the microsecond, which stores keep times to, couldn't be compared with exactly (council r1).
        foreach (var (time, at) in new[]
        {
            ("tenant = 'a' and @Timestamp < '2026-12-03T12:00:00.0000005Z'", 30),
            ("@Timestamp in ['2026-01-01T00:00:00Z', '2026-01-01T00:00:00.0000001Z']", 39),
            // Checked as written: the parser rounds past 100 ns (council r2).
            ("@Timestamp >= '2026-12-03T12:00:00.00000004Z'", 14),
            ("@Timestamp < '2026-12-03T12:00:00.00000096Z'", 13),
            ("@Timestamp >= '2026-12-03T12:00:00.000000001Z'", 14),
            // However the time is written (council r3).
            ("@Timestamp >= '2026-12-03 1:02:03.00000004Z'", 14),
            // Outside what ClickHouse's times hold (council r2).
            ("@Timestamp < '2500-01-01T00:00:00Z'", 13),
            ("@Timestamp > '1899-12-31T00:00:00Z'", 13),
        })
        {
            var refused = Assert.Throws<TqlException>(() => AccessScope.ParseMetricFilter(time));
            Assert.Equal(IntervalConditions.Precision, refused.Message);
            Assert.Equal(at, refused.Span.Start);
        }

        foreach (var refused in new[] { "@TraceId = 'x'", "@Level = 'Error'", "@Timestamp > now()", "metric sum(cpu)", "select count(*)", "tenant = " })
        {
            Assert.Throws<TqlException>(() => AccessScope.ParseMetricFilter(refused));
        }

        AccessScope Of(params (string? Filter, string? Metric)[] policies) =>
            AccessScope.Of([.. policies.Select((p, i) => new AccessRule(i + 1, $"P{i}", p.Filter, [], p.Metric))]);

        // Alone: the policy's filter isn't carried over, whatever it reads.
        Assert.Equal("(tenant = 'a')", Of(("Tenant = 'b' and @Timestamp >= '2026-01-01T00:00:00Z'", "tenant = 'a'")).SeriesFilter!.ToString());
        Assert.Equal("(tenant = 'a')", Of(("@Service = 'web'", "tenant = 'a'")).SeriesFilter!.ToString());
        Assert.True(Of(("Tenant = 'b'", "tenant = 'a'")).Permits(AccessNeed.Series, []));
        Assert.Equal("(tenant = 'a')", Of((null, "tenant = 'a'")).RestrictMetrics(null)!.ToString());
        // A metric filter that reads the time is tested over each data point's whole interval (#433); at their time only to
        // tell whether cumulative points are why a query found none.
        var timed = Of((null, "tenant = 'a' and @Timestamp >= '2026-01-01T00:00:00Z'"), (null, "@Name = 'cpu'"));
        Assert.True(timed.SeriesReadsTime);
        Assert.False(Of((null, "tenant = 'a'")).SeriesReadsTime);
        var whole = Assert.IsType<WholeInterval>(Assert.IsType<AndPredicate>(timed.SeriesFilter).Left);
        Assert.Equal(AccessScope.ParseMetricFilter("tenant = 'a' and @Timestamp >= '2026-01-01T00:00:00Z'").ToString(), whole.Condition.ToString());
        Assert.Equal("(@Name = 'cpu')", Assert.IsType<AndPredicate>(timed.SeriesFilter).Right.ToString());
        Assert.DoesNotContain("whole_interval", timed.RestrictMetricsAtTheirTime()!.ToString(), StringComparison.Ordinal);
        Assert.Contains("whole_interval", timed.RestrictMetrics(null)!.ToString(), StringComparison.Ordinal);
        // What it lets through depends on the store's case mapping when its condition changes case, as any filter's (#432).
        Assert.False(timed.ChangesCase);
        Assert.True(Of((null, "lower(tenant) = 'a' and @Timestamp >= '2026-01-01T00:00:00Z'")).ChangesCase);
        // Several policies AND: a metric filter with a filter carried over, and with another metric filter.
        Assert.Equal("((@Service = 'api') and (tenant = 'a'))", Of(("@Service = 'api'", null), ("Tenant = 'b'", "tenant = 'a'")).SeriesFilter!.ToString());
        Assert.Equal("((tenant = 'a') and (@Name = 'cpu'))", Of((null, "tenant = 'a'"), (null, "@Name = 'cpu'")).SeriesFilter!.ToString());
        // One policy with a filter on more than the series and no metric filter refuses metrics, whatever the others say.
        var refusing = Of((null, "tenant = 'a'"), ("Tenant = 'b'", null));
        Assert.True(refusing.RefusesSeries);
        Assert.Null(refusing.SeriesFilter);
        Assert.False(refusing.Permits(AccessNeed.Series, []));
        Assert.Throws<AccessDeniedException>(() => refusing.RestrictMetrics(null));
        // A metric filter isn't a row filter: HTTP checks and profiles still go by the filter (none here).
        Assert.True(Of((null, "tenant = 'a'")).Permits(AccessNeed.Unfiltered, []));
        // One stored that reads the time other than over whole intervals (or no longer parses) can't be applied: everything is
        // refused.
        const string IfTime = "(if @Timestamp < '2026-01-01T00:00:00Z' then 1 else 0) = 1";
        var broken = Of((null, IfTime));
        Assert.NotNull(broken.Problem);
        Assert.False(broken.Permits(AccessNeed.Scoped, []));
        // The Admin is told which (council r1); a blank one is none, as the scope reads it.
        Assert.Equal("Its metric filter can't be applied: " + IntervalConditions.Refused, TellTail.Data.Access.AccessPolicyService.Problem(new() { Name = "P", MetricFilter = IfTime }));
        Assert.Null(TellTail.Data.Access.AccessPolicyService.Problem(new() { Name = "P", MetricFilter = "hour_of_day(@Timestamp) < 12" }));
        Assert.Equal(
            "Its metric filter can't be applied: " + IntervalConditions.Precision,
            TellTail.Data.Access.AccessPolicyService.Problem(new() { Name = "P", MetricFilter = "@Timestamp < '2026-01-01T00:00:00.0000005Z'" }));
        Assert.StartsWith("Its metric filter no longer parses", TellTail.Data.Access.AccessPolicyService.Problem(new() { Name = "P", MetricFilter = "tenant = " }), StringComparison.Ordinal);
        Assert.Null(TellTail.Data.Access.AccessPolicyService.Problem(new() { Name = "P", MetricFilter = "  " }));

        // A policy without a metric filter keeps the key it had before metric filters: what was read through it (alert
        // rules' groups and history) stays shown. One with a metric filter has another, and a change of it another again.
        var before = AccessScope.Of([new AccessRule(7, "P", "tenant = 'a'", ["Email"])]);
        Assert.Equal("4563a4a6a6a3e99db8c0367873cdee29", before.Key);
        Assert.Equal(before.Key, AccessScope.Of([new AccessRule(7, "P", "tenant = 'a'", ["Email"], "  ")]).Key);
        var withMetrics = AccessScope.Of([new AccessRule(7, "P", "tenant = 'a'", ["Email"], "tenant = 'a'")]);
        Assert.NotEqual(before.Key, withMetrics.Key);
        Assert.NotEqual(withMetrics.Key, AccessScope.Of([new AccessRule(7, "P", "tenant = 'a'", ["Email"], "tenant = 'b'")]).Key);
        Assert.NotEqual(before.PolicyKeys.Single(), withMetrics.PolicyKeys.Single());
    }

    [Fact]
    public async Task Metrics_are_read_through_a_metric_filter_when_the_filter_reads_attributes()
    {
        await AppendMetricsAsync();
        var id = await PolicyAsync(new
        {
            name = "Host a",
            filter = "Tenant = 'a'",
            metricFilter = "host = 'a'",
            hiddenAttributes = new[] { "Email" },
            roles = new[] { Role.Viewer, Role.Editor },
        });
        var refusing = await PolicyAsync(new { name = "Tenant b", filter = "Tenant = 'b'", userIds = new[] { await CreateUserAsync("other", Role.Viewer) } });
        var policies = await _admin.GetFromJsonAsync<JsonElement>("/api/access-policies", Ct);
        var dto = policies.EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == id);
        Assert.Equal("host = 'a'", dto.GetProperty("metricFilter").GetString());
        Assert.False(dto.GetProperty("metricsRefused").GetBoolean());
        var other = policies.EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == refusing);
        Assert.Equal(JsonValueKind.Null, other.GetProperty("metricFilter").ValueKind);
        Assert.True(other.GetProperty("metricsRefused").GetBoolean());

        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var state = await viewer.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        Assert.DoesNotContain("metrics", state.GetProperty("user").GetProperty("access").GetProperty("refused").EnumerateArray().Select(r => r.GetString()));

        // Only the series with host a, without the one carrying an Email: web's cpu (host b) and web.only (no host) aren't.
        var listed = await viewer.GetFromJsonAsync<JsonElement>($"/api/metrics?{Range}", Ct);
        Assert.Equal(["cpu 1"], listed.GetProperty("metrics").EnumerateArray().Select(m => $"{m.GetProperty("name").GetString()} {m.GetProperty("points").GetInt64()}"));
        Assert.Equal("[[2]]", await MetricRowsAsync(viewer, "metric sum(cpu)"));
        Assert.Equal("[[null]]", await MetricRowsAsync(viewer, "metric sum(cpu) where host = 'b' or @Service = 'web'"));
        Assert.Equal("[[2]]", await MetricRowsAsync(viewer, "metric sum(cpu) where host = 'a' or @Service = 'web'"));
        Assert.Equal("[[\"a\",2]]", await MetricRowsAsync(viewer, "metric sum(cpu) group by host"));
        Assert.Equal("[]", await MetricRowsAsync(viewer, "metric sum('web.only')"));
        Assert.Equal("[[152]]", await MetricRowsAsync(_admin, "metric sum(cpu)"));

        // A metric alert rule saves and reads what its Editor may.
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var rule = new { title = "CPU", query = "metric sum(cpu)", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() };
        var alert = await CreateAlertAsync(editor, rule);
        await _server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(alert, T0.AddSeconds(30), Ct);
        Assert.Equal(2, (await AlertStateAsync(_admin, alert)).GetProperty("lastValue").GetDouble());

        // An update that leaves metricFilter out (a client from before it) keeps it (council r1, Sol).
        var renamed = await _admin.PutAsJsonAsync(
            $"/api/access-policies/{id}", new { name = "Host A", filter = "Tenant = 'a'", hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Viewer, Role.Editor } }, Ct);
        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync(Ct));
        Assert.Equal("host = 'a'", (await renamed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("metricFilter").GetString());
        Assert.Equal("[[2]]", await MetricRowsAsync(viewer, "metric sum(cpu)"));

        // Without the metric filter (null), the attribute filter keeps metrics from them again.
        var updated = await _admin.PutAsJsonAsync(
            $"/api/access-policies/{id}",
            new { name = "Host a", filter = "Tenant = 'a'", metricFilter = (string?)null, hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Viewer, Role.Editor } },
            Ct);
        Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/api/metrics?{Range}", Ct)).StatusCode);
        await AssertAlertRefusedAsync(editor, rule, AlertRuleService.MetricsDenied);

        var audit = (await _admin.GetFromJsonAsync<JsonElement>($"/api/audit?action={AuditActions.AccessPolicyUpdate}", Ct)).GetProperty("entries")[0];
        Assert.Contains("Changed metric filter", audit.GetProperty("details").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("host = 'a'", audit.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_metric_filter_that_reads_the_time_but_over_whole_intervals_or_more_than_the_series_is_refused()
    {
        await AssertInvalidAsync(
            new { name = "Time", metricFilter = "(if @Timestamp >= '2026-01-01T00:00:00Z' then 1 else 0) = 1" }, "metricFilter", IntervalConditions.Refused);

        await AssertInvalidAsync(new { name = "Level", metricFilter = "@Level = 'Error'" }, "metricFilter");
        await AssertInvalidAsync(new { name = "Now", metricFilter = "@Timestamp > now()" }, "metricFilter");
        await AssertInvalidAsync(new { name = "Query", metricFilter = "metric sum(cpu)" }, "metricFilter", "not a select, piped or metric query");
        await AssertInvalidAsync(new { name = "Broken", metricFilter = "tenant = " }, "metricFilter");
        await AssertInvalidAsync(new { name = "Number", metricFilter = 5 }, "metricFilter", "Enter a TQL filter, or null for none.");

        // Text that can't be decoded (a lone surrogate) is a 400 on the field too (council r2, Sol).
        var surrogate = await _admin.PostAsync(
            "/api/access-policies", new StringContent("{\"name\":\"Surrogate\",\"metricFilter\":\"\\uD800\"}", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, surrogate.StatusCode);
        Assert.True((await surrogate.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("metricFilter", out _));

        // A blank one in the store is none: an update that leaves the field out saves, and clears it (council r2, Sol).
        var blank = await PolicyAsync(new { name = "Blank" });
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            (await db.AccessPolicies.SingleAsync(p => p.Id == blank, Ct)).MetricFilter = "  ";
            await db.SaveChangesAsync(Ct);
        }

        var renamed = await _admin.PutAsJsonAsync($"/api/access-policies/{blank}", new { name = "Blank again" }, Ct);
        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync(Ct));
        Assert.Equal(JsonValueKind.Null, (await renamed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("metricFilter").ValueKind);
        await PolicyAsync(new { name = "Fine", metricFilter = "  `http.route` like '/api/%' and @Name = 'requests'  " });
        // It may read a name the policy hides: the series carrying it are left out anyway (council r1).
        await PolicyAsync(new { name = "Hidden", hiddenAttributes = new[] { "Email" }, metricFilter = "Email = 'x' or host = 'a'" });
    }

    /// <summary>
    /// A metric filter that reads the time (#433) saves, keeps metrics available, narrows a gauge to the points at times it
    /// allows, and refuses a cumulative metric with a reason rather than showing no data.
    /// </summary>
    [Fact]
    public async Task A_metric_filter_reading_the_time_narrows_gauges_and_refuses_cumulative_metrics()
    {
        MetricPoint Point(string name, MetricType type, int minutes, double value) => new()
        {
            Name = name,
            Type = type,
            Temporality = type == MetricType.Gauge ? MetricTemporalities.Unspecified : MetricTemporalities.Cumulative,
            Monotonic = type != MetricType.Gauge,
            Timestamp = T0.AddMinutes(minutes),
            StartTime = type == MetricType.Gauge ? DateTimeOffset.UnixEpoch : T0.AddHours(-1),
            Value = value,
            Service = "api",
            Resource = new Dictionary<string, string> { ["service.name"] = "api" },
            Attributes = new Dictionary<string, JsonElement> { ["host"] = JsonSerializer.SerializeToElement("a") },
            IngestedAt = T0,
        };

        await _server.Services.GetRequiredService<IMetricStore>().AppendAsync(
        [
            Point("load", MetricType.Gauge, -10, 3), Point("load", MetricType.Gauge, 10, 70),
            Point("hits", MetricType.Sum, -10, 100), Point("hits", MetricType.Sum, 10, 900),
        ], Ct);
        var id = await PolicyAsync(new { name = "Mornings", metricFilter = "host = 'a' and @Timestamp < '2026-12-03T10:00:00Z'", roles = new[] { Role.Viewer, Role.Editor } });
        var dto = (await _admin.GetFromJsonAsync<JsonElement>("/api/access-policies", Ct)).EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == id);
        Assert.False(dto.GetProperty("metricsRefused").GetBoolean());
        Assert.Equal(JsonValueKind.Null, dto.GetProperty("problem").ValueKind);

        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var state = await viewer.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        Assert.DoesNotContain("metrics", state.GetProperty("user").GetProperty("access").GetProperty("refused").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("[[3]]", await MetricRowsAsync(viewer, "metric sum(load)"));
        Assert.Equal("[[73]]", await MetricRowsAsync(_admin, "metric sum(load)"));
        var listed = await viewer.GetFromJsonAsync<JsonElement>($"/api/metrics?{Range}", Ct);
        Assert.Equal(["load 1"], listed.GetProperty("metrics").EnumerateArray().Select(m => $"{m.GetProperty("name").GetString()} {m.GetProperty("points").GetInt64()}"));

        var cumulative = await viewer.PostAsJsonAsync("/api/query", new { query = "metric increase(hits)", from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, cumulative.StatusCode);
        Assert.Contains(AccessScope.CumulativeRefused, await cumulative.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal("[[900]]", await MetricRowsAsync(_admin, "metric increase(hits)"));

        // A metric alert rule of theirs records the reason as its error, not a value of no data (council r2): evaluated
        // when its window holds the point at 09:50, a time the filter allows.
        await CreateUserAsync("ed", Role.Editor);
        var rule = await CreateAlertAsync(await SignInAsync("ed"), new Rule("Hits", "metric increase(hits)"));
        await Runner.EvaluateAsync(rule, T0.AddMinutes(-10).AddSeconds(30), Ct);
        var evaluated = await AlertStateAsync(_admin, rule);
        Assert.Equal(AccessScope.CumulativeRefused, evaluated.GetProperty("lastError").GetString());
        Assert.Equal(JsonValueKind.Null, evaluated.GetProperty("lastValue").ValueKind);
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
