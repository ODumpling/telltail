using System.Globalization;
using System.Text.Json;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// Metrics through an access scope (#399), as every request reads them: narrowed by a row filter reading only what is
/// fixed per series (service, environment, resource attributes), without the series that carry a hidden attribute or
/// resource attribute, and refused for any other filter. Part of <c>StorageConformanceTests.Access</c>.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly DateTimeOffset MA0 = DateTimeOffset.Parse("2026-12-03T14:00:00Z");

    // The api service in eu, without email or the host resource attribute.
    private static readonly AccessScope ApiInEu =
        AccessScope.Of([new AccessRule(1, "API in EU", "@Service = 'api' and @Resource.region = 'eu'", ["email", "@Resource.host"])]);

    private static IMetricQuery ScopedMetrics(Dataset data, AccessScope scope) => new ScopedMetricQuery(data.Metrics, new FixedAccessScope(scope));

    private static async Task<string> RunMetricAsync(IMetricQuery metrics, string query)
    {
        var result = await metrics.RunAsync(TqlParser.ParseMetric(query), MA0.AddHours(-1), MA0.AddHours(1), MA0.AddHours(1), 100, Ct);
        return string.Join("; ", result.Rows.Select(r => string.Join(" ", r.Select(c => c switch
        {
            null => "null",
            DateTimeOffset t => t.ToUniversalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            double d => Math.Round(d, 6).ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(c, CultureInfo.InvariantCulture),
        }))).Order(StringComparer.Ordinal));
    }

    [Theory]
    // Cumulative sums: only the api/eu series without a hidden name (10 → 40); everything else is 100 + 1000 + 7 + 9 more.
    [InlineData("metric increase(requests)", "30", "1146")]
    [InlineData("metric increase(requests) group by route", "/a 30", "/a 1146")]
    [InlineData("metric rate(requests) group by time(1m)", "14:00:00 null; 14:01:00 0.5", "14:00:00 null; 14:01:00 19.1")]
    [InlineData("metric sum(requests)", "50", "1166")]
    // The caller's own or can't widen what the scope allows.
    [InlineData("metric increase(requests) where @Resource.region = 'us' or route = '/a'", "30", "1146")]
    [InlineData("metric increase(requests) where @Service = 'web'", "null", "1000")]
    // Gauges: count, avg and each series' last value, of the allowed series only.
    [InlineData("metric count(cpu)", "2", "7")]
    [InlineData("metric avg(cpu)", "3", "29.857143")]
    [InlineData("metric last(cpu)", "4", "200")]
    // A cumulative histogram: 2 → 6 observations in eu, 0 → 100 in us.
    [InlineData("metric increase(latency)", "4", "104")]
    [InlineData("metric percentile(latency, 50)", "55", "11.730769")]
    public async Task Scoped_metric_queries_count_only_allowed_series(string query, string allowed, string everything)
    {
        var data = await MetricAccessAsync();

        Assert.Equal(allowed, await RunMetricAsync(ScopedMetrics(data, ApiInEu), query));
        Assert.Equal(everything, await RunMetricAsync(data.Metrics, query));
    }

    [Fact]
    public async Task Scoped_metric_lists_show_only_allowed_series_without_hidden_names()
    {
        var data = await MetricAccessAsync();
        var metrics = ScopedMetrics(data, ApiInEu);
        var range = new MetricListQuery { From = MA0.AddHours(-1), To = MA0.AddHours(1) };

        // Counted from the allowed points: web's own metric and the one only series with a hidden name have aren't listed.
        Assert.Equal(
            ["cpu gauge 2", "latency histogram 2", "nullmail gauge 1", "requests sum 2"],
            (await metrics.ListMetricsAsync(range, Ct)).Select(m => $"{m.Name} {m.Type.ToString().ToLowerInvariant()} {m.Points}"));
        Assert.Equal(
            ["cpu", "emails.sent", "latency", "nullmail", "requests", "web.only"],
            (await data.Metrics.ListMetricsAsync(range, Ct)).Select(m => m.Name));

        // Names from the allowed points; email and host never.
        var requests = await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("requests", MA0.AddHours(-1), MA0.AddHours(1)), Ct);
        Assert.Equal(["route"], requests.Attributes);
        Assert.Equal(["region", "service.name"], requests.Resource);
        var nullmail = await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("nullmail"), Ct);
        Assert.Equal(["kind"], nullmail.Attributes);
        Assert.Equal("2", await RunMetricAsync(metrics, "metric sum(nullmail)"));
        Assert.Equal("3", await RunMetricAsync(data.Metrics, "metric sum(nullmail)"));
        Assert.Empty((await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("emails.sent"), Ct)).Attributes);
        Assert.Contains("email", (await data.Metrics.ListMetricAttributesAsync(new MetricAttributeQuery("requests"), Ct)).Attributes);
    }

    /// <summary>
    /// A restricted caller reaches no series, attribute name or label value outside their scope, whatever they group by
    /// or filter on: every group key they can name gives only the allowed series' values.
    /// </summary>
    [Fact]
    public async Task A_restricted_caller_reaches_no_hidden_series_attribute_or_label_value()
    {
        var data = await MetricAccessAsync();
        var metrics = ScopedMetrics(data, ApiInEu);

        foreach (var name in new[] { "requests", "cpu", "latency", "nullmail", "emails.sent", "web.only" })
        {
            var rows = await RunMetricAsync(
                metrics, $"metric count({new StringLiteral(name, default)}) group by @Service, @Environment, @Resource.region, @Resource.service.name, route, kind");
            Assert.All(rows.Split("; ", StringSplitOptions.RemoveEmptyEntries), row => Assert.StartsWith("api prod eu api ", row, StringComparison.Ordinal));
            Assert.DoesNotContain("secret", rows, StringComparison.Ordinal);
            Assert.DoesNotContain("/web", rows, StringComparison.Ordinal);
        }

        // Unrestricted, the same groups have the other series' values: the test data has them to hide.
        Assert.Contains("us", await RunMetricAsync(data.Metrics, "metric count(cpu) group by @Resource.region"), StringComparison.Ordinal);
        Assert.Contains("secret", await RunMetricAsync(data.Metrics, "metric count(cpu) group by kind"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("metric count(cpu) group by email")]
    [InlineData("metric count(cpu) where has(email)")]
    [InlineData("metric count(cpu) where email = 'a@example.com'")]
    [InlineData("metric count(cpu) group by @Resource.host")]
    [InlineData("metric count(cpu) where @Resource.host = 'h1'")]
    [InlineData("metric count(cpu) where starts_with(email, 'a')")]
    // Metrics with no allowed series, or none at all: refused all the same, not empty (council r1).
    [InlineData("metric count(\"emails.sent\") group by email")]
    [InlineData("metric last(\"nothing.here\") where @Resource.host = 'h1'")]
    [InlineData("metric increase(cpu) group by email")]
    public async Task Scoped_metric_queries_refuse_reading_hidden_names(string query)
    {
        var data = await MetricAccessAsync();
        var metrics = ScopedMetrics(data, ApiInEu);

        var refused = await Assert.ThrowsAsync<TqlException>(() => RunMetricAsync(metrics, query));
        Assert.Contains("hidden from you by an access policy", refused.Message, StringComparison.Ordinal);
        if (TqlParser.ParseMetric(query).Where is { } where)
        {
            await Assert.ThrowsAsync<TqlException>(() => metrics.ListMetricsAsync(new MetricListQuery { Scope = where }, Ct));
            await Assert.ThrowsAsync<TqlException>(() => metrics.ListMetricAttributesAsync(new MetricAttributeQuery("cpu", Scope: where), Ct));
        }
    }

    [Theory]
    [InlineData("tenant = 'a'")]
    [InlineData("@Service = 'api' and @Timestamp >= '2026-01-01T00:00:00Z'")]
    [InlineData("hour_of_day(@Timestamp) < 12")]
    [InlineData("@Service = 'api' or @TraceId = '0123456789abcdef0123456789abcdef'")]
    public async Task Metrics_are_refused_to_a_filter_on_more_than_the_series(string filter)
    {
        var data = await MetricAccessAsync();
        var scope = AccessScope.Of([new AccessRule(1, "Scope", filter, [])]);
        Assert.Null(scope.Problem);
        var metrics = ScopedMetrics(data, scope);

        await Assert.ThrowsAsync<AccessDeniedException>(() => metrics.ListMetricsAsync(new MetricListQuery(), Ct));
        await Assert.ThrowsAsync<AccessDeniedException>(() => metrics.ListMetricAttributesAsync(new MetricAttributeQuery("cpu"), Ct));
        await Assert.ThrowsAsync<AccessDeniedException>(() => metrics.QueryMetricAsync(
            new MetricAggregation { Query = TqlParser.ParseMetric("metric count(cpu)"), Type = MetricType.Gauge }, Ct));
    }

    [Fact]
    public async Task A_scope_hiding_only_attributes_reads_every_series_without_them()
    {
        var data = await MetricAccessAsync();
        var metrics = ScopedMetrics(data, AccessScope.Of([new AccessRule(2, "No email", null, ["email"])]));

        // Everything but the series with an email (7): the host one counts, as host isn't hidden here.
        Assert.Equal("1139", await RunMetricAsync(metrics, "metric increase(requests)"));
        Assert.Equal("us 1; eu 4", string.Join("; ", (await RunMetricAsync(metrics, "metric count(cpu) group by @Resource.region")).Split("; ").OrderDescending(StringComparer.Ordinal)));
        Assert.DoesNotContain("emails.sent", (await metrics.ListMetricsAsync(new MetricListQuery(), Ct)).Select(m => m.Name));
    }

    [Fact]
    public async Task Scoped_metric_filters_compare_as_event_filters_do()
    {
        var data = await MetricAccessAsync();
        IMetricQuery Scoped(string filter) => ScopedMetrics(data, AccessScope.Of([new AccessRule(1, "Scope", filter, [])]));

        Assert.Equal("30", await RunMetricAsync(Scoped("@Service in ['api'] and @Resource.region = 'eu' and @Environment = 'prod' and not has(@Resource.host)"), "metric increase(requests) where not has(email)"));
        Assert.Equal("146", await RunMetricAsync(Scoped("@Service ci_contains 'API'"), "metric increase(requests)"));
        Assert.Equal("1000", await RunMetricAsync(Scoped("@Resource.region like 'e%' and not (@Service = 'api')"), "metric increase(requests)"));
        Assert.Equal("", await RunMetricAsync(Scoped("@Service = 'nobody'"), "metric increase(requests)"));
        // Two policies: both filters.
        var both = AccessScope.Of([new AccessRule(1, "API", "@Service = 'api'", []), new AccessRule(2, "US", "@Resource.region = 'us'", [])]);
        Assert.Equal("100", await RunMetricAsync(ScopedMetrics(data, both), "metric increase(requests)"));
    }

    /// <summary>
    /// One series stored under two environments (redaction takes @Environment from the resource as sent, so the same
    /// stored series can have points of each): a filter on it keeps the points it allows, and every increase, count or
    /// last value is taken from those points' own values only, as the same filter written in the query would give
    /// (council r2). A series without an environment is neither.
    /// </summary>
    [Fact]
    public async Task A_series_stored_under_two_environments_shows_only_the_allowed_points()
    {
        MetricPoint Split(int seconds, double value, string? environment, string route = "/s") => new()
        {
            Name = "split",
            Unit = "1",
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = MA0.AddSeconds(seconds),
            StartTime = MA0.AddHours(-2),
            Service = "api",
            Environment = environment,
            Resource = new Dictionary<string, string> { ["service.name"] = "api", ["region"] = "eu" },
            Attributes = Attributes(("route", route)),
            IngestedAt = MA0,
            Value = value,
        };

        MetricPoint[] points =
        [
            // One series: prod 10 → 30, staging 15 → 40, interleaved.
            Split(-30, 10, "prod"), Split(0, 15, "staging"), Split(30, 30, "prod"), Split(60, 40, "staging"),
            // Another, without an environment: 0 → 5.
            Split(0, 0, null, "/n"), Split(60, 5, null, "/n"),
        ];
        var data = await Backend.DatasetAsync("metric-environments", points.Where(p => p.Timestamp <= MA0).ToArray(), points.Where(p => p.Timestamp > MA0).ToArray());
        IMetricQuery Scoped(string filter) => ScopedMetrics(data, AccessScope.Of([new AccessRule(1, "Scope", filter, [])]));

        // Unrestricted, the series is one counter: 10, 15, 30, 40 (5 + 15 + 10), and the other 5.
        Assert.Equal("35", await RunMetricAsync(data.Metrics, "metric increase(split)"));
        foreach (var (filter, increase, count, last) in new[]
        {
            ("@Environment = 'prod'", "20", "2", "30"),
            ("@Environment = 'staging'", "25", "2", "40"),
            ("@Environment in ['prod', 'staging']", "30", "4", "40"),
        })
        {
            var scoped = Scoped(filter);
            Assert.Equal(increase, await RunMetricAsync(scoped, "metric increase(split)"));
            Assert.Equal(count, await RunMetricAsync(scoped, "metric count(split)"));
            Assert.Equal(last, await RunMetricAsync(scoped, "metric last(split)"));
            // As the same filter in the query.
            Assert.Equal(increase, await RunMetricAsync(data.Metrics, $"metric increase(split) where {filter}"));
        }

        // Filters on a series without an environment too: as the same filter in the query.
        foreach (var filter in new[] { "@Environment <> 'prod'", "not (@Environment = 'prod')", "@Environment = null" })
        {
            Assert.Equal(await RunMetricAsync(data.Metrics, $"metric increase(split) where {filter}"), await RunMetricAsync(Scoped(filter), "metric increase(split)"));
            Assert.Equal(
                await RunMetricAsync(data.Metrics, $"metric count(split) where {filter} group by route"),
                await RunMetricAsync(Scoped(filter), "metric count(split) group by route"));
        }
    }

    /// <summary>
    /// A name sent as a sum by an allowed series and, later, as a gauge by one outside the scope: the caller's queries
    /// take the type from the allowed points (the sum), and the list shows only it (council r3).
    /// </summary>
    [Fact]
    public async Task A_metric_type_is_taken_from_the_allowed_points()
    {
        MetricPoint Mixed(int seconds, double value, string service, MetricType type) => new()
        {
            Name = "mixed",
            Unit = "1",
            Type = type,
            Temporality = type == MetricType.Gauge ? MetricTemporalities.Unspecified : MetricTemporalities.Cumulative,
            Monotonic = type == MetricType.Sum,
            Timestamp = MA0.AddSeconds(seconds),
            StartTime = type == MetricType.Gauge ? DateTimeOffset.UnixEpoch : MA0.AddHours(-2),
            Service = service,
            Environment = "prod",
            Resource = new Dictionary<string, string> { ["service.name"] = service, ["region"] = "eu" },
            Attributes = Attributes(("route", "/a")),
            IngestedAt = MA0,
            Value = value,
        };

        MetricPoint[] points = [Mixed(0, 1, "api", MetricType.Sum), Mixed(60, 4, "api", MetricType.Sum), Mixed(90, 100, "web", MetricType.Gauge)];
        var data = await Backend.DatasetAsync("metric-types", points.Where(p => p.Timestamp <= MA0).ToArray(), points.Where(p => p.Timestamp > MA0).ToArray());
        var metrics = ScopedMetrics(data, ApiInEu);
        var range = new MetricListQuery { From = MA0.AddHours(-1), To = MA0.AddHours(1) };

        Assert.Equal(["mixed sum 2"], (await metrics.ListMetricsAsync(range, Ct)).Select(m => $"{m.Name} {m.Type.ToString().ToLowerInvariant()} {m.Points}"));
        Assert.Equal("3", await RunMetricAsync(metrics, "metric increase(mixed)"));
        // Unrestricted, the newer gauge is the metric's type.
        Assert.Equal(["mixed gauge 1", "mixed sum 2"], (await data.Metrics.ListMetricsAsync(range, Ct)).Select(m => $"{m.Name} {m.Type.ToString().ToLowerInvariant()} {m.Points}"));
        Assert.Contains("a gauge", (await Assert.ThrowsAsync<TqlException>(() => RunMetricAsync(data.Metrics, "metric increase(mixed)"))).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Hidden names with dots, as OpenTelemetry's are: a flat attribute key <c>user.email</c> and the resource attribute
    /// <c>host.name</c> leave their series out, and reading them quoted is refused. Unquoted, <c>user.email</c> reads the
    /// path user → email (not the hidden name, so not refused): it finds nothing, as the series with the key aren't read
    /// (council r3).
    /// </summary>
    [Fact]
    public async Task Hidden_names_with_dots_leave_their_series_out()
    {
        MetricPoint Dotted(double value, Dictionary<string, string> resource, Dictionary<string, JsonElement> attributes) => new()
        {
            Name = "dotted",
            Unit = "1",
            Type = MetricType.Gauge,
            Temporality = MetricTemporalities.Unspecified,
            Timestamp = MA0,
            StartTime = DateTimeOffset.UnixEpoch,
            Service = "api",
            Environment = "prod",
            Resource = resource,
            Attributes = attributes,
            IngestedAt = MA0,
            Value = value,
        };

        var api = new Dictionary<string, string> { ["service.name"] = "api" };
        MetricPoint[] points =
        [
            Dotted(1, api, Attributes(("route", "/a"))),
            Dotted(10, api, Attributes(("route", "/a"), ("user.email", "a@example.com"))),
            Dotted(100, new Dictionary<string, string> { ["service.name"] = "api", ["host.name"] = "h1" }, Attributes(("route", "/a"))),
        ];
        var data = await Backend.DatasetAsync("metric-dotted", points);
        var metrics = ScopedMetrics(data, AccessScope.Of([new AccessRule(1, "Dotted", "@Service = 'api'", ["`user.email`", "@Resource.host.name"])]));

        Assert.Equal("111", await RunMetricAsync(data.Metrics, "metric sum(dotted)"));
        Assert.Equal("1", await RunMetricAsync(metrics, "metric sum(dotted)"));
        Assert.Equal("null", await RunMetricAsync(metrics, "metric sum(dotted) where user.email = 'a@example.com'"));
        foreach (var query in new[] { "metric sum(dotted) group by `user.email`", "metric sum(dotted) where has(`user.email`)", "metric sum(dotted) group by @Resource.host.name" })
        {
            var refused = await Assert.ThrowsAsync<TqlException>(() => RunMetricAsync(metrics, query));
            Assert.Contains("hidden from you by an access policy", refused.Message, StringComparison.Ordinal);
        }

        var names = await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("dotted"), Ct);
        Assert.Equal(["route"], names.Attributes);
        Assert.Equal(["service.name"], names.Resource);
    }

    // Hidden keys for the key-set test (#431): dotted, case-folded and prefix look-alikes, and characters JSON or a JSON
    // path escape (quotes, backslash, ', <, &, non-ASCII, a JSON Pointer's / and ~, a path's $ [ ] * and spaces).
    private static readonly string[] OddKeys =
        ["user.email", "a.b.c", "Email", "we\"ird", "back\\slash", "it's", "<b>&amp;", "é", "🙂", "a b", "$.x", "[0]", "a/b~1c", "*", "x\ty"];

    /// <summary>
    /// The series an access scope's hidden attributes leave out (one test of each point's set of keys since #431) are
    /// exactly those the per-key tests before it left out (<c>not has(key) and typeof(key) = null</c> for each,
    /// <see cref="AttributesAbsent.Expanded"/>), and those the in-memory twin leaves out: every point carrying a hidden key,
    /// whatever its value (a JSON null, false, 0, '', an empty object or array, a number too long for 64 bits), and none
    /// carrying only a look-alike (another case, a longer or shorter name, the dotted path's nested object). With no hidden
    /// key, nothing is left out.
    /// </summary>
    [Fact]
    public async Task Hidden_attribute_keys_leave_out_exactly_the_points_carrying_one()
    {
        var values = new[] { "\"x\"", "null", "0", "false", "\"\"", "{}", "[]", "123456789012345678901234567890", "{\"email\":1}" };
        var attributes = new List<Dictionary<string, JsonElement>> { new() };
        foreach (var key in new[] { "email", "emails", "mail", "user" }.Concat(OddKeys))
        {
            attributes.AddRange(values.Select(v => new Dictionary<string, JsonElement> { [key] = JsonDocument.Parse(v).RootElement.Clone() }));
        }

        // Two keys on one point, and a hidden key beside others.
        attributes.Add(new() { ["user.email"] = JsonSerializer.SerializeToElement("x"), ["email"] = JsonSerializer.SerializeToElement<string?>(null) });
        attributes.Add(new() { ["route"] = JsonSerializer.SerializeToElement("/a"), ["é"] = JsonSerializer.SerializeToElement(1), ["kind"] = JsonSerializer.SerializeToElement("k") });

        var points = attributes.Select((a, i) => new MetricPoint
        {
            Name = "keys",
            Unit = "1",
            Type = MetricType.Gauge,
            Temporality = MetricTemporalities.Unspecified,
            Timestamp = MA0.AddSeconds(i % 2 == 0 ? 0 : 30),
            StartTime = DateTimeOffset.UnixEpoch,
            Service = "api",
            Environment = "prod",
            Resource = new Dictionary<string, string> { ["service.name"] = "api" },
            Attributes = new Dictionary<string, JsonElement>(a) { ["id"] = JsonSerializer.SerializeToElement($"p{i}") },
            IngestedAt = MA0,
            Value = 1,
        }).ToArray();
        var data = await Backend.DatasetAsync("metric-hidden-keys", points.Where(p => p.Timestamp <= MA0).ToArray(), points.Where(p => p.Timestamp > MA0).ToArray());
        var byId = TqlParser.ParseMetric("metric count(keys) group by id");

        async Task<string> IdsAsync(IMetricQuery metrics, Predicate? where)
        {
            var result = await metrics.RunAsync(byId with { Where = where }, MA0.AddHours(-1), MA0.AddHours(1), MA0.AddHours(1), 1000, Ct);
            return string.Join(" ", result.Rows.Select(r => Convert.ToString(r[0], CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal));
        }

        string[][] hiddenSets = [[], ["email"], ["email", "user.email", "é"], OddKeys, .. OddKeys.Select(k => new[] { k })];
        foreach (var hidden in hiddenSets)
        {
            var scope = AccessScope.Of([new AccessRule(1, "Keys", null, [.. hidden.Select(TqlNames.Name)])]);
            Assert.Null(scope.Problem);
            Assert.Equal(hidden.Order(StringComparer.Ordinal), scope.HiddenAttributes.Order(StringComparer.Ordinal));
            var expected = string.Join(" ", points.Where(p => !hidden.Any(p.Attributes.ContainsKey)).Select(p => p.Attributes["id"].GetString()).Order(StringComparer.Ordinal));
            var label = string.Join(", ", hidden);

            // The scope's own test, the per-key tests it stands for, and the in-memory twin: the same points.
            async Task SameAsync(string form, IMetricQuery metrics, Predicate? where)
            {
                var actual = await IdsAsync(metrics, where);
                Assert.True(expected == actual, $"{form}, hiding [{label}]: expected [{expected}], got [{actual}]");
            }

            await SameAsync("scope", ScopedMetrics(data, scope), null);
            if (hidden.Length == 0)
            {
                // Nothing hidden: no test at all.
                Assert.Null(scope.HiddenSeries);
                continue;
            }

            var absent = new AttributesAbsent(hidden, default);
            await SameAsync("per-key tests", data.Metrics, absent.Expanded());
            await SameAsync("key set", data.Metrics, absent);
            var (tests, set) = (EventPredicate.Compile(absent.Expanded()), EventPredicate.Compile(absent));
            var allowed = points.Where(p => !hidden.Any(p.Attributes.ContainsKey)).ToList();
            Assert.Equal(points.Select(p => allowed.Contains(p)), points.Select(p => set(AsEvent(p))));
            Assert.Equal(points.Select(p => allowed.Contains(p)), points.Select(p => tests(AsEvent(p))));

            // Lists translate a scope on their own: the allowed points, counted, and their names, as they are (the store's
            // own list, before a caller's names are taken out).
            var range = new MetricListQuery { From = MA0.AddHours(-1), To = MA0.AddHours(1), Scope = absent };
            Assert.Equal((long)allowed.Count, (await data.Metrics.ListMetricsAsync(range, Ct)).Single(m => m.Name == "keys").Points);
            Assert.Equal(
                allowed.SelectMany(p => p.Attributes.Keys).Distinct().Order(StringComparer.Ordinal),
                (await data.Metrics.ListMetricAttributesAsync(new MetricAttributeQuery("keys", MA0.AddHours(-1), MA0.AddHours(1), absent), Ct)).Attributes.Order(StringComparer.Ordinal));
        }

        // A scope hiding nothing reads every point; one hiding a key no point has, all of them too.
        Assert.Equal(points.Length, (await IdsAsync(data.Metrics, null)).Split(' ').Length);
        Assert.Equal(points.Length, (await IdsAsync(data.Metrics, new AttributesAbsent(["nobody"], default))).Split(' ').Length);
    }

    private static LogEvent AsEvent(MetricPoint point) => new()
    {
        Id = Guid.Empty,
        Timestamp = point.Timestamp,
        IngestedAt = point.IngestedAt,
        Level = "Information",
        MessageTemplate = "",
        Message = "",
        TemplateHash = 0,
        Attributes = point.Attributes,
    };

    // #428: a policy whose filter reads an attribute (so not carried over), with a metric filter on the data points'
    // tenant and the metric's name, hiding email.
    private static readonly AccessScope MetricTenantA = AccessScope.Of(
        [new AccessRule(1, "Tenant A", "Tenant = 'a'", ["email"], "tenant = 'a' and @Name != 'secret.ops'")]);

    [Theory]
    // Cumulative sums: tenant a's api (10 → 40) and web (0 → 1000) series; not b's (0 → 100), a's with an email (0 → 7),
    // a's in upper case (0 → 5) or the one without a tenant (0 → 9).
    [InlineData("metric increase(requests)", "1030")]
    [InlineData("metric increase(requests) group by tenant", "a 1030")]
    [InlineData("metric increase(requests) group by @Service", "api 30; web 1000")]
    [InlineData("metric rate(requests) group by time(1m)", "14:00:00 null; 14:01:00 17.166667")]
    [InlineData("metric sum(requests)", "1050")]
    // The caller's own or can't widen what the metric filter allows.
    [InlineData("metric increase(requests) where tenant = 'b' or tenant = 'A' or not has(tenant)", "null")]
    [InlineData("metric increase(requests) where tenant = 'b' or @Service = 'web'", "1000")]
    // Gauges: a's series only.
    [InlineData("metric count(cpu)", "2")]
    [InlineData("metric avg(cpu)", "3")]
    [InlineData("metric last(cpu)", "4")]
    // A cumulative histogram: a's 2 → 6 observations, not b's 0 → 100.
    [InlineData("metric increase(latency)", "4")]
    [InlineData("metric percentile(latency, 50)", "55")]
    // The metric filter's name condition: tenant a's own series of secret.ops aren't read.
    [InlineData("metric count(\"secret.ops\")", "")]
    public async Task A_metric_filter_counts_only_the_series_it_allows(string query, string allowed)
    {
        var data = await MetricFilterAsync();

        Assert.Equal(allowed, await RunMetricAsync(ScopedMetrics(data, MetricTenantA), query));
        // Unrestricted, the other series count: the test data has them to leave out.
        Assert.NotEqual(allowed, await RunMetricAsync(data.Metrics, query));
    }

    [Fact]
    public async Task A_metric_filter_lists_only_allowed_series_and_names()
    {
        var data = await MetricFilterAsync();
        var metrics = ScopedMetrics(data, MetricTenantA);
        var range = new MetricListQuery { From = MA0.AddHours(-1), To = MA0.AddHours(1) };

        Assert.Equal(
            ["cpu gauge 2", "latency histogram 2", "requests sum 4", "team gauge 2"],
            (await metrics.ListMetricsAsync(range, Ct)).Select(m => $"{m.Name} {m.Type.ToString().ToLowerInvariant()} {m.Points}"));
        Assert.Equal(
            ["b.only", "cpu", "latency", "requests", "secret.ops", "team"],
            (await data.Metrics.ListMetricsAsync(range, Ct)).Select(m => m.Name));

        // Attribute names from the allowed points: not email (hidden), nor what only b's series have (region).
        var requests = await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("requests", MA0.AddHours(-1), MA0.AddHours(1)), Ct);
        Assert.Equal(["route", "tenant"], requests.Attributes);
        Assert.Equal(["service.name"], requests.Resource);
        var everything = await data.Metrics.ListMetricAttributesAsync(new MetricAttributeQuery("requests", MA0.AddHours(-1), MA0.AddHours(1)), Ct);
        Assert.Equal(["email", "region", "route", "tenant"], everything.Attributes);
        Assert.Empty((await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("secret.ops"), Ct)).Attributes);
        Assert.Empty((await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("b.only"), Ct)).Attributes);
    }

    /// <summary>
    /// Through a metric filter, a restricted caller reaches no series, metric, attribute name or label value outside it,
    /// whatever they group by or filter on.
    /// </summary>
    [Fact]
    public async Task Through_a_metric_filter_a_caller_reaches_no_other_series_or_label_value()
    {
        var data = await MetricFilterAsync();
        var metrics = ScopedMetrics(data, MetricTenantA);

        foreach (var name in new[] { "requests", "cpu", "latency", "team", "secret.ops", "b.only" })
        {
            var rows = await RunMetricAsync(
                metrics, $"metric count({new StringLiteral(name, default)}) group by tenant, @Service, route, region, kind, `team.name`");
            Assert.All(rows.Split("; ", StringSplitOptions.RemoveEmptyEntries), row => Assert.StartsWith("a ", row, StringComparison.Ordinal));
            foreach (var outside in new[] { " b ", " A ", "secret", "/b", " us " })
            {
                Assert.DoesNotContain(outside, rows, StringComparison.Ordinal);
            }
        }

        Assert.Contains("secret", await RunMetricAsync(data.Metrics, "metric count(cpu) group by kind"), StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<TqlException>(() => RunMetricAsync(metrics, "metric count(requests) group by email"));
        Assert.Contains("hidden from you by an access policy", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metric_filters_and_carried_over_filters_and_together()
    {
        var data = await MetricFilterAsync();
        IMetricQuery Scoped(params AccessRule[] rules) => ScopedMetrics(data, AccessScope.Of(rules));

        // A metric filter with a filter carried over (#399): both (a's api series, its email one too: nothing is hidden here).
        Assert.Equal("37", await RunMetricAsync(
            Scoped(new AccessRule(1, "A", "Tenant = 'a'", [], "tenant = 'a'"), new AccessRule(2, "API", "@Service = 'api'", [])), "metric increase(requests)"));
        // Two metric filters: both.
        Assert.Equal("1000", await RunMetricAsync(
            Scoped(new AccessRule(1, "A", null, [], "tenant = 'a'"), new AccessRule(2, "Web", null, [], "@Service = 'web'")), "metric increase(requests)"));
        // A metric filter on a name with dots, quoted.
        Assert.Equal("5", await RunMetricAsync(Scoped(new AccessRule(1, "X", null, [], "`team.name` = 'x'")), "metric sum(team)"));
        // A metric filter and one policy that keeps metrics from the caller: refused, not narrowed.
        var refusing = ScopedMetrics(data, AccessScope.Of([new AccessRule(1, "A", null, [], "tenant = 'a'"), new AccessRule(2, "B", "Tenant = 'b'", [])]));
        await Assert.ThrowsAsync<AccessDeniedException>(() => refusing.ListMetricsAsync(new MetricListQuery(), Ct));
        await Assert.ThrowsAsync<AccessDeniedException>(() => RunMetricAsync(refusing, "metric increase(requests)"));
    }

    // Council r1 (Opus): a metric filter may read a name its policy hides (it is the Admin's): the series carrying that
    // name are left out all the same, and the caller's reads aren't refused for what the scope itself reads.
    [Fact]
    public async Task A_metric_filter_reading_a_hidden_name_still_leaves_its_series_out()
    {
        var data = await MetricFilterAsync();
        var metrics = ScopedMetrics(data, AccessScope.Of([new AccessRule(1, "B", null, ["email"], "email = 'a@example.com' or tenant = 'b'")]));

        Assert.Equal("100", await RunMetricAsync(metrics, "metric increase(requests)"));
        Assert.Equal("b 100", await RunMetricAsync(metrics, "metric increase(requests) group by tenant"));
        Assert.Equal(
            ["b.only", "cpu", "latency", "requests"],
            (await metrics.ListMetricsAsync(new MetricListQuery { From = MA0.AddHours(-1), To = MA0.AddHours(1) }, Ct)).Select(m => m.Name));
        Assert.DoesNotContain("email", (await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("requests"), Ct)).Attributes);
    }

    // Council r1 (Opus): a metric filter on an array attribute's elements.
    [Fact]
    public async Task A_metric_filter_can_match_array_elements()
    {
        MetricPoint Tagged(double value, params string[] tags) => new()
        {
            Name = "tagged",
            Unit = "1",
            Type = MetricType.Gauge,
            Temporality = MetricTemporalities.Unspecified,
            Timestamp = MA0,
            StartTime = DateTimeOffset.UnixEpoch,
            Service = "api",
            Environment = "prod",
            Resource = new Dictionary<string, string> { ["service.name"] = "api" },
            Attributes = tags.Length == 0 ? Attributes(("route", "/a")) : Attributes(("route", "/a"), ("tags", tags)),
            IngestedAt = MA0,
            Value = value,
        };

        MetricPoint[] points = [Tagged(1, "a", "x"), Tagged(2, "b"), Tagged(4)];
        var data = await Backend.DatasetAsync("metric-filter-array", points);
        IMetricQuery Scoped(string metricFilter) => ScopedMetrics(data, AccessScope.Of([new AccessRule(1, "Tags", null, [], metricFilter)]));

        Assert.Equal("7", await RunMetricAsync(data.Metrics, "metric sum(tagged)"));
        Assert.Equal("1", await RunMetricAsync(Scoped("tags[?] = 'a'"), "metric sum(tagged)"));
        Assert.Equal("6", await RunMetricAsync(Scoped("not (tags[?] = 'a')"), "metric sum(tagged)"));
    }

    // Tenant-tagged series at MA0 (sealed) and a minute later (hot), cumulative ones from a start before the range.
    private Task<Dataset> MetricFilterAsync()
    {
        var points = MetricFilterPoints();
        return Backend.DatasetAsync("metric-filter", points.Where(p => p.Timestamp <= MA0).ToArray(), points.Where(p => p.Timestamp > MA0).ToArray());
    }

    private static MetricPoint[] MetricFilterPoints()
    {
        MetricPoint Point(string name, MetricType type, int seconds, string service, params (string Key, object Value)[] attributes) => new()
        {
            Name = name,
            Unit = "1",
            Type = type,
            Temporality = type == MetricType.Gauge ? MetricTemporalities.Unspecified : MetricTemporalities.Cumulative,
            Monotonic = type == MetricType.Sum,
            Timestamp = MA0.AddSeconds(seconds),
            StartTime = type == MetricType.Gauge ? DateTimeOffset.UnixEpoch : MA0.AddHours(-2),
            Service = service,
            Environment = "prod",
            Resource = new Dictionary<string, string> { ["service.name"] = service },
            Attributes = Attributes(attributes),
            IngestedAt = MA0,
        };

        MetricPoint Requests(int seconds, double value, string service, params (string Key, object Value)[] attributes) =>
            Point("requests", MetricType.Sum, seconds, service, [("route", "/a"), .. attributes]) with { Value = value };

        MetricPoint Latency(int seconds, long count, long[] buckets, string tenant) =>
            Point("latency", MetricType.Histogram, seconds, "api", ("route", "/a"), ("tenant", tenant)) with
            {
                Count = count,
                Sum = count * 10,
                Min = 1,
                Max = 500,
                Bounds = [10, 100],
                BucketCounts = buckets,
            };

        return
        [
            // requests: a/api 10 → 40, a/web 0 → 1000 (allowed); b 0 → 100 (in region us); a with an email 0 → 7; A 0 → 5; no tenant 0 → 9.
            Requests(0, 10, "api", ("tenant", "a")),
            Requests(60, 40, "api", ("tenant", "a")),
            Requests(0, 0, "web", ("tenant", "a")),
            Requests(60, 1000, "web", ("tenant", "a")),
            Requests(0, 0, "api", ("tenant", "b"), ("region", "us")),
            Requests(60, 100, "api", ("tenant", "b"), ("region", "us")),
            Requests(0, 0, "api", ("tenant", "a"), ("email", "a@example.com")),
            Requests(60, 7, "api", ("tenant", "a"), ("email", "a@example.com")),
            Requests(0, 0, "api", ("tenant", "A")),
            Requests(60, 5, "api", ("tenant", "A")),
            Requests(0, 0, "api"),
            Requests(60, 9, "api"),

            // cpu: a 2, 4 (allowed); b 50 (kind secret); a with an email 7.
            Point("cpu", MetricType.Gauge, 0, "api", ("tenant", "a"), ("kind", "plain")) with { Value = 2 },
            Point("cpu", MetricType.Gauge, 10, "api", ("tenant", "a"), ("kind", "plain")) with { Value = 4 },
            Point("cpu", MetricType.Gauge, 0, "api", ("tenant", "b"), ("kind", "secret")) with { Value = 50 },
            Point("cpu", MetricType.Gauge, 0, "api", ("tenant", "a"), ("kind", "plain"), ("email", "a@example.com")) with { Value = 7 },

            Latency(0, 2, [1, 1, 0], "a"),
            Latency(60, 6, [2, 3, 1], "a"),
            Latency(0, 0, [0, 0, 0], "b"),
            Latency(60, 100, [50, 50, 0], "b"),

            // A name with dots: team.name x 5, y 6 (both tenant a).
            Point("team", MetricType.Gauge, 0, "api", ("tenant", "a"), ("team.name", "x")) with { Value = 5 },
            Point("team", MetricType.Gauge, 0, "api", ("tenant", "a"), ("team.name", "y")) with { Value = 6 },

            // Tenant a's series of a metric the metric filter leaves out by name, and a metric only tenant b sends.
            Point("secret.ops", MetricType.Gauge, 0, "api", ("tenant", "a"), ("kind", "secret")) with { Value = 1 },
            Point("b.only", MetricType.Gauge, 0, "api", ("tenant", "b"), ("route", "/b")) with { Value = 1 },
        ];
    }

    // Each series twice: at MA0 (sealed) and a minute later (hot), cumulative ones from a start before the range.
    private Task<Dataset> MetricAccessAsync()
    {
        var points = MetricAccessPoints();
        return Backend.DatasetAsync("metric-access", points.Where(p => p.Timestamp <= MA0).ToArray(), points.Where(p => p.Timestamp > MA0).ToArray());
    }

    private static MetricPoint[] MetricAccessPoints()
    {
        var start = MA0.AddHours(-2);
        Dictionary<string, string> Resource(string service, string region, string? host = null)
        {
            var resource = new Dictionary<string, string> { ["service.name"] = service, ["region"] = region };
            if (host is not null)
            {
                resource["host"] = host;
            }

            return resource;
        }

        MetricPoint Point(string name, MetricType type, int seconds, string service, Dictionary<string, string> resource, Dictionary<string, JsonElement> attributes) => new()
        {
            Name = name,
            Unit = "1",
            Type = type,
            Temporality = type == MetricType.Gauge ? MetricTemporalities.Unspecified : MetricTemporalities.Cumulative,
            Monotonic = type == MetricType.Sum,
            Timestamp = MA0.AddSeconds(seconds),
            StartTime = type == MetricType.Gauge ? DateTimeOffset.UnixEpoch : start,
            Service = service,
            Environment = "prod",
            Resource = resource,
            Attributes = attributes,
            IngestedAt = MA0,
        };

        MetricPoint Requests(int seconds, double value, string service, Dictionary<string, string> resource, string? email = null) =>
            Point("requests", MetricType.Sum, seconds, service, resource, email is null ? Attributes(("route", "/a")) : Attributes(("route", "/a"), ("email", email))) with
            {
                Value = value,
            };

        MetricPoint Cpu(int seconds, double value, string service, Dictionary<string, string> resource, string kind, string? email = null) =>
            Point("cpu", MetricType.Gauge, seconds, service, resource, email is null ? Attributes(("route", "/a"), ("kind", kind)) : Attributes(("route", "/a"), ("kind", kind), ("email", email))) with
            {
                Value = value,
            };

        MetricPoint Latency(int seconds, long count, long[] buckets, string region) =>
            Point("latency", MetricType.Histogram, seconds, "api", Resource("api", region), Attributes(("route", "/a"))) with
            {
                Count = count,
                Sum = count * 10,
                Min = 1,
                Max = 500,
                Bounds = [10, 100],
                BucketCounts = buckets,
            };

        var nullEmail = new Dictionary<string, JsonElement>
        {
            ["route"] = JsonSerializer.SerializeToElement("/n"),
            ["email"] = JsonSerializer.SerializeToElement<string?>(null),
        };

        return
        [
            // requests: api/eu (allowed) 10 → 40; api/us 0 → 100; web/eu 0 → 1000; api/eu with an email 0 → 7; api/eu on host h1 0 → 9.
            Requests(0, 10, "api", Resource("api", "eu")),
            Requests(60, 40, "api", Resource("api", "eu")),
            Requests(0, 0, "api", Resource("api", "us")),
            Requests(60, 100, "api", Resource("api", "us")),
            Requests(0, 0, "web", Resource("web", "eu")),
            Requests(60, 1000, "web", Resource("web", "eu")),
            Requests(0, 0, "api", Resource("api", "eu"), email: "a@example.com"),
            Requests(60, 7, "api", Resource("api", "eu"), email: "a@example.com"),
            Requests(0, 0, "api", Resource("api", "eu", host: "h1")),
            Requests(60, 9, "api", Resource("api", "eu", host: "h1")),

            // cpu: api/eu (allowed) 2, 4; api/us 50; web/eu 100 (kind secret); api/eu with an email 7, 9; api/eu on h1 37.
            Cpu(0, 2, "api", Resource("api", "eu"), "plain"),
            Cpu(10, 4, "api", Resource("api", "eu"), "plain"),
            Cpu(0, 50, "api", Resource("api", "us"), "plain"),
            Cpu(0, 100, "web", Resource("web", "eu"), "secret"),
            Cpu(0, 7, "api", Resource("api", "eu"), "secret", email: "a@example.com"),
            Cpu(10, 9, "api", Resource("api", "eu"), "secret", email: "a@example.com"),
            Cpu(10, 37, "api", Resource("api", "eu", host: "h1"), "secret"),

            Latency(0, 2, [1, 1, 0], "eu"),
            Latency(60, 6, [2, 3, 1], "eu"),
            Latency(0, 0, [0, 0, 0], "us"),
            Latency(60, 100, [50, 50, 0], "us"),

            // A metric with a series whose email is a JSON null (has() is false for it, but the key is there: left out, council
            // r1) and one without email at all (allowed).
            Point("nullmail", MetricType.Gauge, 0, "api", Resource("api", "eu"), nullEmail) with { Value = 1 },
            Point("nullmail", MetricType.Gauge, 0, "api", Resource("api", "eu"), Attributes(("kind", "plain"))) with { Value = 2 },

            // Metrics whose only series are outside the scope.
            Point("emails.sent", MetricType.Gauge, 0, "api", Resource("api", "eu"), Attributes(("email", "b@example.com"))) with { Value = 1 },
            Point("web.only", MetricType.Gauge, 0, "web", Resource("web", "eu"), Attributes(("route", "/web"))) with { Value = 1 },
        ];
    }

    // #433: metric filters that read the time. B is noon UTC on Thursday 2026-12-03; every point the filters leave out holds
    // a value no sum of the allowed ones makes (a power of ten of its own), so any of it showing up shows in the result.
    private static readonly DateTimeOffset B = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);

    private const string Before = "tenant = 'a' and @Timestamp < '2026-12-03T12:00:00Z'";

    private static AccessScope TimeScope(params string[] metricFilters) =>
        AccessScope.Of([.. metricFilters.Select((f, i) => new AccessRule(i + 1, $"P{i}", "Tenant = 'a'", [], f))]);

    private static Task<string> RunTimeAsync(IMetricQuery metrics, string query) => RunMetricAsync(metrics, query, B.AddDays(-2), B.AddDays(2));

    private static async Task<string> RunMetricAsync(IMetricQuery metrics, string query, DateTimeOffset from, DateTimeOffset to)
    {
        var result = await metrics.RunAsync(TqlParser.ParseMetric(query), from, to, to, 100, Ct);
        return string.Join("; ", result.Rows.Select(r => string.Join(" ", r.Select(c => c switch
        {
            null => "null",
            DateTimeOffset t => t.ToUniversalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            double d => Math.Round(d, 6).ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(c, CultureInfo.InvariantCulture),
        }))).Order(StringComparer.Ordinal));
    }

    [Theory]
    // Gauges at a time before noon: a's 1 and 2 (not 4000 at noon, 100 after it, b's 10000).
    [InlineData(Before, "metric sum(temp)", "3")]
    [InlineData(Before, "metric count(temp)", "2")]
    [InlineData(Before, "metric avg(temp)", "1.5")]
    [InlineData(Before, "metric max(temp)", "2")]
    [InlineData(Before, "metric last(temp)", "2")]
    // Delta sums whose whole interval is before noon: 1 and 2. Not the one straddling noon (1000), after it (10000), of an
    // unknown start (50000), zero-width (200000), two hours long (400000), from 12:59:30 (2000000), Wednesday to Friday
    // (8000000), b's.
    [InlineData(Before, "metric increase(sent)", "3")]
    [InlineData(Before, "metric sum(sent)", "3")]
    [InlineData(Before, "metric count(sent)", "2")]
    [InlineData(Before, "metric max(sent)", "2")]
    [InlineData(Before, "metric last(sent)", "2")]
    [InlineData(Before, "metric rate(sent) group by time(1m)", "11:58:00 0.016667; 11:59:00 0.033333")]
    // A cutoff inside a bucket: a rate is of the bucket's whole minute, not the part of it the condition allows (council r9).
    [InlineData("tenant = 'a' and @Timestamp < '2026-12-03T11:59:30Z'", "metric rate(sent) group by time(1m)", "11:58:00 0.016667; 11:59:00 0.033333")]
    [InlineData(Before, "metric increase(sent) group by tenant", "a 3")]
    // A delta histogram: the 2 observations (1 to 5) before noon, not the straddling 100 (0.5 to 900) or the later 50.
    [InlineData(Before, "metric count(wait)", "2")]
    [InlineData(Before, "metric sum(wait)", "6")]
    [InlineData(Before, "metric avg(wait)", "3")]
    [InlineData(Before, "metric max(wait)", "5")]
    [InlineData(Before, "metric min(wait)", "1")]
    [InlineData(Before, "metric percentile(wait, 99)", "4.96")]
    // A name with a delta series and a cumulative one: the delta's 6 only, not the counter's 1000 → 3000.
    [InlineData(Before, "metric increase(mix)", "6")]
    // The same set of times written otherwise.
    [InlineData("tenant = 'a' and not (@Timestamp >= '2026-12-03T12:00:00Z')", "metric increase(sent)", "3")]
    [InlineData("not (tenant != 'a' or @Timestamp >= '2026-12-03T12:00:00Z')", "metric sum(temp)", "3")]
    // Not exactly noon: every interval that holds noon is left out (the straddling one, the two-hour one, Wednesday to
    // Friday), the gauge at noon too.
    [InlineData("tenant = 'a' and @Timestamp != '2026-12-03T12:00:00Z'", "metric increase(sent)", "2010012")]
    [InlineData("tenant = 'a' and not (@Timestamp in ['2026-12-03T12:00:00Z', '2026-12-04T12:00:00Z'])", "metric increase(sent)", "2010007")]
    [InlineData("tenant = 'a' and @Timestamp != '2026-12-03T12:00:00Z'", "metric sum(temp)", "103")]
    // In a list of instants: a gauge at one; no delta has a zero-length interval of known start.
    [InlineData("tenant = 'a' and @Timestamp in ['2026-12-03T11:58:00Z', '2026-12-03T12:01:00Z']", "metric sum(temp)", "101")]
    [InlineData("tenant = 'a' and @Timestamp in ['2026-12-03T11:58:00Z', '2026-12-03T12:01:00Z']", "metric increase(sent)", "")]
    // Not in hour 12: an interval that touches it is left out, the two-hour one from 11:00 to 13:00 too (both its ends are
    // allowed); 1, 2 and 4 (13:00:30 to 13:01:30) are counted.
    [InlineData("tenant = 'a' and hour_of_day(@Timestamp) != 12", "metric increase(sent)", "7")]
    [InlineData("tenant = 'a' and not (hour_of_day(@Timestamp) = 12)", "metric increase(sent)", "7")]
    [InlineData("tenant = 'a' and hour_of_day(@Timestamp) != 12", "metric max(wait)", "5")]
    [InlineData("tenant = 'a' and hour_of_day(@Timestamp) != 12", "metric min(wait)", "1")]
    // Not on Thursday: only Friday's 5; Wednesday to Friday holds Thursday (both its ends are allowed).
    [InlineData("tenant = 'a' and day_of_week(@Timestamp) != 4", "metric increase(sent)", "5")]
    // A day and a microsecond is past the bound, whatever its ends; exactly a day isn't (council r10).
    [InlineData("day_of_week(@Timestamp) != 4", "metric increase(daily)", "10")]
    // Branches: a before noon, b from noon (b's straddling 70000 and earlier 800000 aren't).
    [InlineData("(tenant = 'a' and @Timestamp < '2026-12-03T12:00:00Z') or (tenant = 'b' and @Timestamp >= '2026-12-03T12:00:00Z')", "metric increase(sent)", "303")]
    [InlineData("(tenant = 'a' and @Timestamp < '2026-12-03T12:00:00Z') or (tenant = 'b' and @Timestamp >= '2026-12-03T12:00:00Z')", "metric increase(sent) group by tenant", "a 3; b 300")]
    // A branch that holds whatever the time lets a cumulative series through whole: every increase of it.
    [InlineData("tenant = 'a' and (@Timestamp < '2026-12-03T12:00:00Z' or @Name = 'total')", "metric increase(total)", "507")]
    [InlineData("tenant = 'a' and (@Timestamp < '2026-12-03T12:00:00Z' or @Name = 'total')", "metric increase(sent)", "3")]
    // edge (council r1): 11:30 to 12:20 (1), 10:00 to 11:00 (10), 09:00 to a microsecond after 10:00 (100), Wednesday 23:00
    // to Thursday 01:00 (1000), 12:00 to 12:30 (10000); a sum of unspecified temporality (100000) only whatever the time.
    // Sent to the 100 ns, stored floored to the microsecond (council r2): 100 ns before 10:00 to 10:30 (1000000), 10:30 to
    // 100 ns after 11:00 (10000000).
    // Within an hour across one, both hours allowed: counted; a microsecond over an hour: not.
    [InlineData("tenant = 'a' and hour_of_day(@Timestamp) >= 9 and hour_of_day(@Timestamp) <= 12", "metric increase(edge)", "11010011")]
    // Within a day across midnight, both days allowed: counted.
    [InlineData("tenant = 'a' and day_of_week(@Timestamp) >= 3 and day_of_week(@Timestamp) <= 4", "metric increase(edge)", "11011111")]
    [InlineData("tenant = 'a' and day_of_week(@Timestamp) = 4", "metric increase(edge)", "11010111")]
    // > and >= at the start; <= at the end, where a stored end may stand for one up to a microsecond later: 10:00 to
    // 11:00 isn't let through by <= 11:00, but is by <= a microsecond after it.
    [InlineData("tenant = 'a' and @Timestamp > '2026-12-03T10:00:00Z'", "metric increase(edge)", "10010001")]
    [InlineData("tenant = 'a' and @Timestamp >= '2026-12-03T10:00:00Z'", "metric increase(edge)", "10010011")]
    [InlineData("tenant = 'a' and @Timestamp <= '2026-12-03T11:00:00Z'", "metric increase(edge)", "1001100")]
    [InlineData("tenant = 'a' and @Timestamp <= '2026-12-03T11:00:00.000001Z'", "metric increase(edge)", "11001110")]
    [InlineData("tenant = 'a' and not (@Timestamp > '2026-12-03T11:00:00Z')", "metric increase(edge)", "1001100")]
    // = on a gauge: the one at that time.
    [InlineData("tenant = 'a' and @Timestamp = '2026-12-03T11:59:00Z'", "metric sum(temp)", "2")]
    // A calendar read inside an if is read at both ends too: only deltas of tenant a from 12:00 on, within an hour.
    [InlineData("(if hour_of_day(@Timestamp) >= 12 then tenant else 'x') = 'a'", "metric increase(sent)", "2010009")]
    // An or between conditions is tested branch by branch: 11:59:30 to 12:00:30 is in neither hour whole, so left out;
    // inside one comparison the or is of the comparison's value, which holds at both ends of that delta (council r9).
    [InlineData("tenant = 'a' and (hour_of_day(@Timestamp) = 11 or hour_of_day(@Timestamp) = 12)", "metric increase(sent)", "10008")]
    [InlineData("tenant = 'a' and (if hour_of_day(@Timestamp) = 11 or hour_of_day(@Timestamp) = 12 then 1 else 0) = 1", "metric increase(sent)", "11008")]
    // Inside an array match too: the delta across noon starts at hour 11, which isn't in hours (council r7).
    [InlineData("hours[?] = hour_of_day(@Timestamp)", "metric increase(hours)", "10")]
    public async Task A_time_condition_counts_only_points_it_covers_whole(string metricFilter, string query, string allowed)
    {
        var data = await MetricTimeAsync();

        Assert.Equal(allowed, await RunTimeAsync(ScopedMetrics(data, TimeScope(metricFilter)), query));
        // The same with every value the store can pack packed, times included (council r6).
        Assert.Equal(allowed, await PackedAsync(() => RunTimeAsync(ScopedMetrics(data, TimeScope(metricFilter)), query)));
        // Unrestricted, the points it leaves out count: the test data has them to leave out.
        Assert.NotEqual(allowed, await RunTimeAsync(data.Metrics, query));
    }

    /// <summary>
    /// Cumulative sums and histograms aren't let through by a time condition (a point holds everything since its series
    /// started, and the reset one since a start after noon): a query of one is refused with the reason, not answered with
    /// nothing, whatever function it asks for.
    /// </summary>
    [Theory]
    [InlineData(Before, "metric increase(total)")]
    [InlineData(Before, "metric rate(total) group by time(1m)")]
    [InlineData(Before, "metric last(total)")]
    [InlineData(Before, "metric sum(total) group by tenant")]
    [InlineData(Before, "metric percentile(\"wait.total\", 50)")]
    [InlineData(Before, "metric count(\"wait.total\")")]
    [InlineData("tenant = 'a' and hour_of_day(@Timestamp) != 12", "metric increase(total)")]
    [InlineData("tenant = 'a' and @Timestamp >= '2026-12-03T12:00:00Z'", "metric increase(total)")]
    // Any cumulative point at an allowed time, whatever else has the same time (council r2): at 12:01, a cumulative point
    // and a delta from 11:59, written in either order.
    [InlineData("tenant = 'a' and @Timestamp >= '2026-12-03T12:00:00Z'", "metric increase(\"tie.a\")")]
    [InlineData("tenant = 'a' and @Timestamp >= '2026-12-03T12:00:00Z'", "metric increase(\"tie.b\")")]
    // A sum of unspecified temporality is let through only as a cumulative one is, and refused as one (council r2).
    [InlineData(Before, "metric increase(loose)")]
    // The caller's own where isn't why: b's total, which a may not read, is refused as a's is.
    [InlineData(Before, "metric increase(total) where tenant = 'b'")]
    public async Task A_time_condition_refuses_cumulative_metrics_with_the_reason(string metricFilter, string query)
    {
        var data = await MetricTimeAsync();

        var refused = await Assert.ThrowsAsync<CumulativeRefusedException>(() => RunTimeAsync(ScopedMetrics(data, TimeScope(metricFilter)), query));
        Assert.Equal(AccessScope.CumulativeRefused, refused.Message);
        await Assert.ThrowsAsync<CumulativeRefusedException>(() => PackedAsync(() => RunTimeAsync(ScopedMetrics(data, TimeScope(metricFilter)), query)));
        Assert.NotEqual("", await RunTimeAsync(data.Metrics, query));
    }

    [Fact]
    public async Task A_time_condition_finding_nothing_but_deltas_it_leaves_out_or_no_points_is_no_data()
    {
        var data = await MetricTimeAsync();

        // Deltas that only straddle the times it allows, metrics with no point at an allowed time, and a cumulative
        // metric at no allowed time: no data, not refused (nothing there tells them apart from no data).
        Assert.Equal("", await RunMetricAsync(ScopedMetrics(data, TimeScope(Before)), "metric increase(sent)", B.AddSeconds(-20), B.AddSeconds(40)));
        Assert.Equal("", await RunTimeAsync(ScopedMetrics(data, TimeScope("tenant = 'a' and @Timestamp < '2026-12-01T00:00:00Z'")), "metric increase(total)"));
        Assert.Equal("", await RunTimeAsync(ScopedMetrics(data, TimeScope(Before)), "metric increase(\"nothing.here\")"));
        // A metric with points it lets through isn't refused for a where that matches only its cumulative ones: the check
        // reads only the name and the range (council r1). Nor is a where on the clock looked at.
        Assert.Equal("null", await RunTimeAsync(ScopedMetrics(data, TimeScope(Before)), "metric increase(mix) where kind = 'cumulative'"));
        var clock = await Assert.ThrowsAsync<CumulativeRefusedException>(
            () => RunTimeAsync(ScopedMetrics(data, TimeScope(Before)), "metric increase(total) where @Timestamp >= now() - 10m"));
        Assert.Equal(AccessScope.CumulativeRefused, clock.Message);
        // The check reads only what the caller may: not a series a hidden name leaves out, nor a tenant another policy does
        // (council r3), so those are no data, as the same with no point would be.
        await Assert.ThrowsAsync<CumulativeRefusedException>(() => RunTimeAsync(ScopedMetrics(data, TimeScope(Before)), "metric increase(secretive)"));
        var hiding = AccessScope.Of([new AccessRule(1, "P", "Tenant = 'a'", ["secret"], Before)]);
        Assert.Equal("", await RunTimeAsync(ScopedMetrics(data, hiding), "metric increase(secretive)"));
        Assert.Equal("", await RunTimeAsync(ScopedMetrics(data, TimeScope(Before, "tenant = 'b'")), "metric increase(total)"));
        // Nor a cumulative point the policies let through whole (a branch that holds whatever the time): refusing for one
        // ingested since the query found nothing would be wrong (council r3).
        var whole = ScopedMetrics(data, TimeScope("tenant = 'a' and (@Timestamp < '2026-12-03T12:00:00Z' or @Name = 'total')"));
        await whole.ExplainNoneAsync(TqlParser.ParseMetric("metric increase(total)"), B.AddDays(-2), B.AddDays(2), Ct);
        await Assert.ThrowsAsync<CumulativeRefusedException>(
            () => ScopedMetrics(data, TimeScope(Before)).ExplainNoneAsync(TqlParser.ParseMetric("metric increase(total)"), B.AddDays(-2), B.AddDays(2), Ct));
        // A filter without a time condition reads cumulative metrics as before (#428).
        Assert.Equal("507", await RunTimeAsync(ScopedMetrics(data, TimeScope("tenant = 'a'")), "metric increase(total)"));
    }

    [Fact]
    public async Task A_time_condition_lists_only_metrics_and_names_of_points_it_covers_whole()
    {
        var data = await MetricTimeAsync();
        var metrics = ScopedMetrics(data, TimeScope(Before));
        var range = new MetricListQuery { From = B.AddDays(-2), To = B.AddDays(2) };

        // total and wait.total are cumulative; later.only has no point before noon.
        Assert.Equal(
            ["edge sum 5", "mix sum 1", "sent sum 2", "temp gauge 2", "wait histogram 1"],
            (await metrics.ListMetricsAsync(range, Ct)).Select(m => $"{m.Name} {m.Type.ToString().ToLowerInvariant()} {m.Points}"));
        Assert.Contains("total", (await data.Metrics.ListMetricsAsync(range, Ct)).Select(m => m.Name));
        // Last seen at the newest point let through, not one left out (council r8).
        Assert.Equal(B.AddMinutes(-1), Assert.Single(await metrics.ListMetricsAsync(range with { Name = "sent" }, Ct)).LastSeen);
        Assert.NotEqual(B.AddMinutes(-1), Assert.Single(await data.Metrics.ListMetricsAsync(range with { Name = "sent" }, Ct)).LastSeen);

        // late is an attribute only of a series after noon: not listed, nor a label value.
        var names = await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("temp", B.AddDays(-2), B.AddDays(2)), Ct);
        Assert.Equal(["tenant"], names.Attributes);
        Assert.Contains("late", (await data.Metrics.ListMetricAttributesAsync(new MetricAttributeQuery("temp", B.AddDays(-2), B.AddDays(2)), Ct)).Attributes);
        Assert.Equal("null 3", await RunTimeAsync(metrics, "metric sum(temp) group by late"));
        Assert.Equal("11:58:00 1; 11:59:00 2", await RunTimeAsync(metrics, "metric sum(temp) group by time(1m)"));
        Assert.Empty((await metrics.ListMetricAttributesAsync(new MetricAttributeQuery("later.only", B.AddDays(-2), B.AddDays(2)), Ct)).Attributes);
    }

    /// <summary>
    /// A metric's attribute names under a time condition come from deltas it covers whole, sampled after the scope: a
    /// full sample of newer deltas that straddle its cutoff (their ends allowed, their starts not) shows none of theirs
    /// (council r10).
    /// </summary>
    [Fact]
    public async Task A_time_conditions_attribute_names_are_sampled_from_deltas_it_covers_whole()
    {
        MetricPoint Delta(DateTimeOffset start, DateTimeOffset at, string attribute) => new()
        {
            Name = "jobs.sampled",
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Delta,
            Monotonic = true,
            Timestamp = at,
            StartTime = start,
            Value = 1,
            Service = "api",
            Resource = new Dictionary<string, string> { ["service.name"] = "api" },
            Attributes = Attributes((attribute, "x")),
            IngestedAt = at,
        };

        MetricPoint[] points =
        [
            Delta(B, B.AddMinutes(1), "visible"),
            .. Enumerable.Range(0, MetricAttributes.SampleSize).Select(i => Delta(B.AddMinutes(-1), B.AddMinutes(2).AddMilliseconds(i), "excluded")),
        ];
        var data = await Backend.DatasetAsync("metric-time-sample", points);
        var metrics = ScopedMetrics(data, TimeScope("@Timestamp >= '2026-12-03T12:00:00Z'"));
        var query = new MetricAttributeQuery("jobs.sampled", B.AddHours(-1), B.AddHours(1));

        Assert.Equal(["visible"], (await metrics.ListMetricAttributesAsync(query, Ct)).Attributes);
        Assert.Equal(["excluded"], (await data.Metrics.ListMetricAttributesAsync(query, Ct)).Attributes);
    }

    [Fact]
    public async Task A_time_condition_ands_with_other_policies_and_the_callers_own_where()
    {
        var data = await MetricTimeAsync();

        // Two policies: before noon, and not temp.
        var both = ScopedMetrics(data, TimeScope(Before, "@Name != 'temp'"));
        Assert.Equal("", await RunTimeAsync(both, "metric sum(temp)"));
        Assert.Equal("3", await RunTimeAsync(both, "metric increase(sent)"));
        // One policy's branch that lets total through whatever the time doesn't let it through another's time condition
        // (council r4): it isn't listed, and a query of it is refused.
        var noon = ScopedMetrics(data, TimeScope(
            "tenant = 'a' and (@Name = 'total' or @Timestamp < '2026-12-03T12:00:00Z')", "@Timestamp >= '2026-12-03T12:00:00Z'"));
        Assert.DoesNotContain("total", (await noon.ListMetricsAsync(new MetricListQuery { From = B.AddDays(-2), To = B.AddDays(2) }, Ct)).Select(m => m.Name));
        Assert.Equal(AccessScope.CumulativeRefused, (await Assert.ThrowsAsync<CumulativeRefusedException>(() => RunTimeAsync(noon, "metric increase(total)"))).Message);
        // The caller's own or (on the time too) can't widen it.
        var before = ScopedMetrics(data, TimeScope(Before));
        Assert.Equal("3", await RunTimeAsync(before, "metric increase(sent) where @Timestamp >= '2026-12-03T12:00:00Z' or tenant = 'a' or tenant = 'b'"));
        Assert.Equal("null", await RunTimeAsync(before, "metric increase(sent) where @Timestamp >= '2026-12-03T12:00:00Z'"));
        Assert.Equal("1", await RunTimeAsync(before, "metric increase(sent) where hour_of_day(@Timestamp) = 11 and @Timestamp < '2026-12-03T11:58:30Z'"));
    }

    // Points before noon sealed, the rest hot.
    private Task<Dataset> MetricTimeAsync()
    {
        var points = MetricTimePoints();
        return Backend.DatasetAsync("metric-time", points.Where(p => p.Timestamp < B).ToArray(), points.Where(p => p.Timestamp >= B).ToArray());
    }

    private static MetricPoint[] MetricTimePoints()
    {
        DateTimeOffset At(string time) => DateTimeOffset.Parse(time.Length <= 8 ? $"2026-12-03T{time}Z" : time, CultureInfo.InvariantCulture);

        MetricPoint Point(string name, MetricType type, string temporality, string start, string time, string tenant, params (string Key, object Value)[] attributes) => new()
        {
            Name = name,
            Unit = "1",
            Type = type,
            Temporality = temporality,
            Monotonic = type == MetricType.Sum,
            Timestamp = At(time),
            StartTime = start == "" ? DateTimeOffset.UnixEpoch : At(start),
            Service = "api",
            Environment = "prod",
            Resource = new Dictionary<string, string> { ["service.name"] = "api" },
            Attributes = Attributes([("tenant", tenant), .. attributes]),
            IngestedAt = At(time),
        };

        MetricPoint Temp(string time, double value, string tenant = "a", params (string Key, object Value)[] attributes) =>
            Point("temp", MetricType.Gauge, MetricTemporalities.Unspecified, "", time, tenant, attributes) with { Value = value };

        MetricPoint Sent(string start, string time, double value, string tenant = "a") =>
            Point("sent", MetricType.Sum, MetricTemporalities.Delta, start, time, tenant) with { Value = value };

        MetricPoint Edge(string start, string time, double value) =>
            Point("edge", MetricType.Sum, MetricTemporalities.Delta, start, time, "a") with { Value = value };

        MetricPoint Total(string start, string time, double value) =>
            Point("total", MetricType.Sum, MetricTemporalities.Cumulative, start, time, "a") with { Value = value };

        MetricPoint Wait(string name, string temporality, string start, string time, long count, long[] buckets, double sum, double min, double max) =>
            Point(name, MetricType.Histogram, temporality, start, time, "a") with
            {
                Count = count,
                Sum = sum,
                Min = min,
                Max = max,
                Bounds = [10, 100],
                BucketCounts = buckets,
            };

        return
        [
            Temp("11:58:00", 1),
            Temp("11:59:00", 2),
            Temp("12:00:00", 4000),
            Temp("12:01:00", 100, "a", ("late", "x")),
            Temp("11:58:00", 10000, "b"),

            Sent("11:57:00", "11:58:00", 1),
            Sent("11:58:00", "11:59:00", 2),
            Sent("11:59:30", "12:00:30", 1000),
            Sent("12:00:30", "12:01:30", 10000),
            Sent("", "11:50:00", 50000),
            Sent("11:55:00", "11:55:00", 200000),
            Sent("11:00:00", "13:00:00", 400000),
            Sent("12:59:30", "13:00:30", 2000000),
            Sent("13:00:30", "13:01:30", 4),
            Sent("2026-12-02T12:00:00Z", "2026-12-04T12:00:00Z", 8000000),
            Sent("2026-12-04T12:00:00Z", "2026-12-04T12:01:00Z", 5),
            Sent("11:57:00", "11:58:00", 800000, "b"),
            Sent("11:59:30", "12:00:30", 70000, "b"),
            Sent("12:02:00", "12:03:00", 300, "b"),

            Wait("wait", MetricTemporalities.Delta, "11:58:00", "11:59:00", 2, [2, 0, 0], 6, 1, 5),
            Wait("wait", MetricTemporalities.Delta, "11:59:30", "12:00:30", 100, [1, 0, 99], 50000, 0.5, 900),
            Wait("wait", MetricTemporalities.Delta, "12:01:00", "12:02:00", 50, [0, 50, 0], 2500, 20, 90),
            Wait("wait.total", MetricTemporalities.Cumulative, "11:00:00", "11:58:00", 10, [10, 0, 0], 30, 1, 5),
            Wait("wait.total", MetricTemporalities.Cumulative, "11:00:00", "12:01:00", 70, [10, 0, 60], 30030, 1, 900),

            // A counter from 11:00, reset after noon (a start at 12:00:40).
            Total("11:00:00", "11:58:00", 100),
            Total("11:00:00", "11:59:00", 110),
            Total("11:00:00", "12:01:00", 500),
            Total("12:00:40", "12:02:00", 7),
            Point("total", MetricType.Sum, MetricTemporalities.Cumulative, "11:00:00", "11:58:00", "b") with { Value = 0 },
            Point("total", MetricType.Sum, MetricTemporalities.Cumulative, "11:00:00", "11:59:00", "b") with { Value = 90000000 },

            Point("loose", MetricType.Sum, MetricTemporalities.Unspecified, "11:10:00", "11:20:00", "a") with { Value = 3 },
            Point("secretive", MetricType.Sum, MetricTemporalities.Cumulative, "11:00:00", "11:59:00", "a", ("secret", "x")) with { Value = 5 },
            Point("tie.a", MetricType.Sum, MetricTemporalities.Cumulative, "11:00:00", "12:01:00", "a") with { Value = 10 },
            Point("tie.a", MetricType.Sum, MetricTemporalities.Delta, "11:59:00", "12:01:00", "a", ("kind", "delta")) with { Value = 1 },
            Point("tie.b", MetricType.Sum, MetricTemporalities.Delta, "11:59:00", "12:01:00", "a", ("kind", "delta")) with { Value = 1 },
            Point("tie.b", MetricType.Sum, MetricTemporalities.Cumulative, "11:00:00", "12:01:00", "a") with { Value = 10 },

            // A day's bound (council r10): Wednesday's last microsecond to Friday, all of Thursday between ends of other
            // days; and Friday to Saturday, exactly a day.
            Point("daily", MetricType.Sum, MetricTemporalities.Delta, "2026-12-02T23:59:59.999999Z", "2026-12-04T00:00:00Z", "c") with { Value = 1 },
            Point("daily", MetricType.Sum, MetricTemporalities.Delta, "2026-12-04T00:00:00Z", "2026-12-05T00:00:00Z", "c") with { Value = 10 },

            // An hour read inside an array match (council r7): of hours = [12], a delta across noon and one after it.
            Point("hours", MetricType.Sum, MetricTemporalities.Delta, "11:59:30", "12:00:30", "c", ("hours", new[] { 12 })) with { Value = 1 },
            Point("hours", MetricType.Sum, MetricTemporalities.Delta, "12:00:30", "12:01:00", "c", ("hours", new[] { 12 })) with { Value = 10 },

            Edge("11:30:00", "12:20:00", 1),
            Edge("10:00:00", "11:00:00", 10),
            Edge("09:00:00", "2026-12-03T10:00:00.000001Z", 100),
            Edge("2026-12-02T23:00:00Z", "01:00:00", 1000),
            Edge("12:00:00", "12:30:00", 10000),
            Edge("2026-12-03T09:59:59.9999999Z", "10:30:00", 1000000),
            Edge("10:30:00", "2026-12-03T11:00:00.0000001Z", 10000000),
            Point("edge", MetricType.Sum, MetricTemporalities.Unspecified, "11:10:00", "11:20:00", "a", ("kind", "unspecified")) with { Value = 100000 },

            Point("mix", MetricType.Sum, MetricTemporalities.Delta, "11:58:00", "11:59:00", "a", ("kind", "delta")) with { Value = 6 },
            Point("mix", MetricType.Sum, MetricTemporalities.Cumulative, "11:00:00", "11:58:00", "a", ("kind", "cumulative")) with { Value = 1000 },
            Point("mix", MetricType.Sum, MetricTemporalities.Cumulative, "11:00:00", "11:59:00", "a", ("kind", "cumulative")) with { Value = 3000 },

            Temp("12:05:00", 1, "a") with { Name = "later.only", Attributes = Attributes(("tenant", "a"), ("after", "x")) },
        ];
    }
}
