using System.Text.Json;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// Reads through an access scope (#181), as every request reads: the scope's filter ANDed into searches, aggregates,
/// piped queries, autocomplete and trace reads on the store itself; hidden attributes refused in queries and removed from
/// what comes back.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly DateTimeOffset AccessT0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z");

    private static Batch[] AccessData() =>
    [
        new[]
        {
            AccessEvent(1, "api", "order placed", """{ "tenant": "a", "email": "a1@example.com", "user": { "email": "nested@example.com", "id": 1 }, "user.email": "flat@example.com" }""", "h1"),
            AccessEvent(2, "api", "order failed", """{ "tenant": "b", "email": "b1@example.com" }""", "h2"),
        },
        new[]
        {
            AccessEvent(3, "web", "page viewed", """{ "tenant": "a", "email": "a2@example.com" }""", "h1"),
            AccessEvent(4, "web", "secret b", """{ "tenant": "b", "code": 7 }""", "h3"),
            AccessEvent(5, "web", "no tenant", """{ "code": 9 }""", "h3"),
        },
    ];

    // Tenant a only, without email or the host resource attribute.
    private static readonly AccessScope TenantA = AccessScope.Of([new AccessRule(1, "Tenant A", "tenant = 'a'", ["email", "@Resource.host"])]);

    [Fact]
    public async Task Scoped_searches_return_only_allowed_rows_without_hidden_attributes()
    {
        var data = await Backend.DatasetAsync("access", AccessData());
        var events = new ScopedEventQuery(data.Query, new FixedAccessScope(TenantA));

        var found = await events.SearchAsync(new EventSearch { Limit = 100 }, Ct);

        Assert.Equal(["page viewed", "order placed"], found.Select(e => e.Message));
        Assert.All(found, e => Assert.False(e.Attributes.ContainsKey("email")));
        Assert.All(found, e => Assert.False(e.Resource.ContainsKey("host")));
        Assert.All(found, e => Assert.Equal("eu", e.Resource["region"]));
        // Only the top-level key is hidden: a nested email and a flat dotted key are other attributes.
        var placed = found.Single(e => e.Message == "order placed");
        Assert.Equal("nested@example.com", placed.Attributes["user"].GetProperty("email").GetString());
        Assert.Equal("flat@example.com", placed.Attributes["user.email"].GetString());

        // The caller's own filter is ANDed with the scope's: no way around it with or.
        var widened = await events.SearchAsync(new EventSearch { Limit = 100, Filter = TqlParser.Parse("tenant = 'b' or @Level = 'Information'") }, Ct);
        Assert.Equal(["page viewed", "order placed"], widened.Select(e => e.Message));
        Assert.Empty(await events.SearchAsync(new EventSearch { Limit = 100, Filter = TqlParser.Parse("'secret'") }, Ct));
    }

    [Theory]
    [InlineData("email = 'b1@example.com'")]
    [InlineData("has(email)")]
    [InlineData("@Resource.host = 'h2'")]
    [InlineData("starts_with(email, 'b')")]
    public async Task Scoped_searches_refuse_filters_reading_hidden_attributes(string filter)
    {
        var data = await Backend.DatasetAsync("access", AccessData());
        var events = new ScopedEventQuery(data.Query, new FixedAccessScope(TenantA));

        var parsed = TqlParser.Parse(filter);
        var refused = await Assert.ThrowsAsync<TqlException>(() => events.SearchAsync(new EventSearch { Filter = parsed }, Ct));

        Assert.Contains("hidden from you by an access policy", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("select count(*) group by tenant", "a|2")]
    [InlineData("select count(*) where tenant = 'b' or @Level = 'Information' group by @Service", "api|1;web|1")]
    [InlineData("select count(*)", "2")]
    [InlineData("| stats count(*) as n by tenant", "a|2")]
    [InlineData("tenant != 'a' or @Level = 'Information' | stats count(*) as n by tenant", "a|2")]
    [InlineData("| parse @Message '(\\w+) (\\w+)' as first, second | stats count(*) as n by first | sort first", "order|1;page|1")]
    [InlineData("| eval t = tenant | stats count(*) as n by t", "a|2")]
    // A joined query reads only allowed rows too (#341): api 1 and web 1 of tenant a, none of tenant b.
    [InlineData("| join (| stats count(*) as all by @Service) on @Service | stats count(*) as n by @Service, all", "api|1|1;web|1|1")]
    [InlineData("| join (tenant = 'b' or @Level = 'Information' | stats count(*) as b by tenant) on tenant | stats count(*) as n by b", "2|2")]
    [InlineData("| stats count(*) as n | join (tenant != 'a' | stats count(*) as others)", "2|0")]
    public async Task Scoped_aggregates_and_piped_queries_count_only_allowed_rows(string query, string expected)
    {
        var data = await Backend.DatasetAsync("access", AccessData());
        var events = new ScopedEventQuery(data.Query, new FixedAccessScope(TenantA));

        var result = await events.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate(query), Limit = 100 }, Ct);

        // In any order: the stores order groups of equal counts as they will.
        Assert.Equal(expected, string.Join(';', result.Rows.Select(r => string.Join('|', r.Select(c => Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture)))).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("select count(*) group by email")]
    [InlineData("select count(distinct email)")]
    [InlineData("select count(*) where has(email)")]
    [InlineData("select count(*) group by @Resource.host")]
    [InlineData("| eval e = email | stats count(*) by e")]
    [InlineData("| parse email '(.*)@' as local | stats count(*) by local")]
    [InlineData("| sort email | limit 1")]
    [InlineData("| fields email")]
    [InlineData("| join (| stats count(*) as n by email) on email = tenant")]
    [InlineData("| join (has(email) | stats count(*) as n)")]
    [InlineData("| join (| stats count(distinct @Resource.host) as hosts)")]
    [InlineData("| join (| eval e = email | stats count(*) as n by e) on e = @Service")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service = email")]
    public async Task Scoped_aggregates_refuse_queries_reading_hidden_attributes(string query)
    {
        var data = await Backend.DatasetAsync("access", AccessData());
        var events = new ScopedEventQuery(data.Query, new FixedAccessScope(TenantA));

        var parsed = TqlParser.ParseAggregate(query);
        var refused = await Assert.ThrowsAsync<TqlException>(() => events.AggregateAsync(new EventAggregation { Query = parsed }, Ct));
        Assert.Contains("hidden from you by an access policy", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scoped_autocomplete_samples_only_allowed_rows_without_hidden_names()
    {
        var data = await Backend.DatasetAsync("access", AccessData());
        var events = new ScopedEventQuery(data.Query, new FixedAccessScope(TenantA));

        var catalog = await events.ListPropertiesAsync(1000, Ct);

        var paths = catalog.Attributes.Select(a => string.Join('.', a.Path)).ToList();
        Assert.Contains("tenant", paths);
        Assert.DoesNotContain("email", paths);
        Assert.DoesNotContain("code", paths);
        Assert.DoesNotContain(catalog.Resource, r => r.Key == "host");
        Assert.DoesNotContain(catalog.Attributes.Single(a => string.Join('.', a.Path) == "tenant").Values, v => v.ValueKind == JsonValueKind.String && v.GetString() == "b");
    }

    [Fact]
    public async Task A_scope_hiding_only_attributes_reads_every_row()
    {
        var data = await Backend.DatasetAsync("access", AccessData());
        var hidden = AccessScope.Of([new AccessRule(2, "No email", null, ["email"])]);
        var events = new ScopedEventQuery(data.Query, new FixedAccessScope(hidden));

        var found = await events.SearchAsync(new EventSearch { Limit = 100 }, Ct);

        Assert.Equal(5, found.Count);
        Assert.All(found, e => Assert.False(e.Attributes.ContainsKey("email")));
        Assert.Equal("5", Convert.ToString((await events.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") }, Ct)).Rows[0][0], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Scoped_trace_reads_see_only_allowed_spans_without_hidden_attributes()
    {
        var data = await AccessTracesAsync();
        var scope = AccessScope.Of([new AccessRule(1, "API only", "@Service = 'api'", ["`http.route`", "@Resource.host"])]);
        var traces = new ScopedTraceQuery(data.Traces, new FixedAccessScope(scope));

        var spans = await traces.GetTraceAsync(TraceA, cancellationToken: Ct);
        var listed = await traces.ListTracesAsync(new TraceSearch { Limit = 10 }, Ct);
        var byDb = await traces.ListTracesAsync(new TraceSearch { Limit = 10, Filter = TqlParser.Parse("@Service = 'db'", TqlTarget.Spans) }, Ct);

        var span = Assert.Single(spans);
        Assert.Equal("api", span.Service);
        Assert.False(span.Attributes.ContainsKey("http.route"));
        Assert.False(span.Resource.ContainsKey("host"));
        Assert.Empty(await traces.GetTraceAsync(TraceB, cancellationToken: Ct));
        // Summaries count only the spans the scope allows: the db span (an error) isn't there.
        var summary = Assert.Single(listed);
        Assert.Equal((TraceA, 1, 0), (summary.TraceId, summary.SpanCount, summary.ErrorCount));
        Assert.Empty(byDb);
        await Assert.ThrowsAsync<TqlException>(() => traces.ListTracesAsync(new TraceSearch { Filter = TqlParser.Parse("`http.route` = '/orders'", TqlTarget.Spans) }, Ct));
    }

    /// <summary>
    /// The store keeps a span's first copy in one of two ways, and writes a heavy filter (a scope's too) once: summaries
    /// count only the scope's spans whichever it is.
    /// </summary>
    [Fact]
    public async Task Scoped_trace_summaries_count_only_allowed_spans_however_the_store_finds_them()
    {
        var data = await AccessTracesAsync();
        const string Api = "@Service = 'api'";
        var heavy = Api + " or (z=y";
        while (!IsHeavyTraceFilter(heavy + ")"))
        {
            heavy += " or z=y";
        }

        // The embedded store has one way, and runs a heavy filter as any other (slowly).
        var store = data.Traces as ClickHouseEventStore;
        var own = store?.LimitByInOrder ?? false;
        try
        {
            foreach (var limitBy in store is null ? [own] : new[] { true, false })
            {
                store?.LimitByInOrder = limitBy;
                foreach (var filter in store is null ? [Api] : new[] { Api, heavy + ")" })
                {
                    var traces = new ScopedTraceQuery(data.Traces, new FixedAccessScope(AccessScope.Of([new AccessRule(1, "API only", filter, [])])));
                    foreach (var search in new[] { null, "@Status != 'Error'" })
                    {
                        var listed = await traces.ListTracesAsync(
                            new TraceSearch { Limit = 10, Filter = search is null ? null : TqlParser.Parse(search, TqlTarget.Spans) }, Ct);
                        var summary = Assert.Single(listed);
                        Assert.Equal((TraceA, 1, 0, "api"), (summary.TraceId, summary.SpanCount, summary.ErrorCount, summary.RootService));
                    }

                    Assert.Empty(await traces.ListTracesAsync(new TraceSearch { Limit = 10, Filter = TqlParser.Parse("@Service = 'db'", TqlTarget.Spans) }, Ct));
                }
            }
        }
        finally
        {
            store?.LimitByInOrder = own;
        }
    }

    /// <summary>
    /// Service performance counts only the requests a scope allows, by an attribute too (the embedded store then reads
    /// every column), and of a request stored twice the first copy the scope allows.
    /// </summary>
    [Fact]
    public async Task Scoped_service_performance_counts_only_allowed_requests()
    {
        static Span Request(string trace, DateTimeOffset start, int ms, string route, string service = "api", string status = SpanStatuses.Unset) =>
            Span(trace, "00000000000000a1", start, ms, service: service, status: status, route: route);

        // The range is [T0, T0 + 1 h), the previous period [T0 - 1 h, T0).
        var data = await Backend.DatasetAsync("access-performance",
            new[]
            {
                Request("d0000000000000000000000000000001", T0.AddMinutes(1), 10, "/a"),
                Request("d0000000000000000000000000000002", T0.AddMinutes(2), 20, "/b", status: SpanStatuses.Error),
                Request("d0000000000000000000000000000003", T0.AddMinutes(3), 30, "/b"),
                Request("d0000000000000000000000000000004", T0.AddMinutes(4), 40, "/a", service: "web"),
                Request("d0000000000000000000000000000005", T0.AddMinutes(-30), 50, "/a"),
            },
            new[]
            {
                // A later copy of the 30 ms request, which the scope allows where it doesn't the first.
                Request("d0000000000000000000000000000003", T0.AddMinutes(3), 35, "/a") with { IngestedAt = T0.AddDays(1) },
            });
        var range = new ServicePerformanceQuery { From = T0, To = T0.AddHours(1) };
        var scope = AccessScope.Of([new AccessRule(1, "Route a", "`http.route` = '/a'", [])]);
        var performance = new ScopedServicePerformanceQuery(data.ServicePerformance, new FixedAccessScope(scope));
        static string Rows(IEnumerable<RequestStatsRow> rows) =>
            string.Join(", ", rows.Select(r => $"{r.Name} {r.Current.Requests}/{r.Current.Errors} ({r.Previous.Requests}/{r.Previous.Errors})"));

        Assert.Equal("api 3/1 (1/0), web 1/0 (0/0)", Rows(await data.ServicePerformance.GetServicesAsync(range, Ct)));
        var services = await performance.GetServicesAsync(range, Ct);
        Assert.Equal("api 2/0 (1/0), web 1/0 (0/0)", Rows(services));
        // 10 ms and the allowed copy's 35 ms.
        Assert.Equal(22.5e6, services[0].Current.P50Ns!.Value, 1e3);

        var api = range with { Service = "api" };
        var operations = await performance.GetOperationsAsync(api with { Operation = "GET /orders" }, Ct);
        Assert.Equal("GET /orders 2/0 (1/0)", Rows(operations.Operations));
        Assert.Equal("api 2/0 (1/0), GET /orders 2/0 (1/0)", Rows([operations.Total, operations.Selected!]));
        Assert.Equal(
            ["10000000-20000000 1/0", "20000000-50000000 1/0", "50000000-100000000 0/1"],
            (await performance.GetLatencyHistogramAsync(api, Ct)).Select(b => $"{b.MinNs}-{b.MaxNs} {b.Current}/{b.Previous}"));
        Assert.Equal(
            [(T0.AddMinutes(1), 1L), (T0.AddMinutes(3), 1L)],
            (await performance.GetRequestSeriesAsync(api, TimeSpan.FromMinutes(1), Ct)).Select(p => (p.Start, p.Stats.Requests)));

        // A scope nothing matches: no services, and a service's numbers are all none.
        var none = new ScopedServicePerformanceQuery(
            data.ServicePerformance, new FixedAccessScope(AccessScope.Of([new AccessRule(2, "Nobody", "@Service = 'nobody'", [])])));
        Assert.Empty(await none.GetServicesAsync(range, Ct));
        Assert.Equal("api 0/0 (0/0)", Rows([(await none.GetOperationsAsync(api, Ct)).Total]));
        Assert.Empty(await none.GetLatencyHistogramAsync(api, Ct));
        Assert.Empty(await none.GetRequestSeriesAsync(api, TimeSpan.FromMinutes(1), Ct));
    }

    /// <summary>
    /// The service map counts only the spans a scope allows (by a resource attribute too: the embedded store then reads
    /// every column), and a span whose parent the scope doesn't allow is an entry from no one, as one whose parent isn't
    /// stored; a scope hiding an attribute the map is named by refuses it.
    /// </summary>
    [Fact]
    public async Task Scoped_service_map_counts_only_allowed_spans()
    {
        // e1: web (host b) calls api (host a); e2: web calls api, both host a, its api span stored first on host b (999 ms),
        // then again on host a (20 ms).
        var data = await Backend.DatasetAsync("access-service-map",
            new[]
            {
                Span("e0000000000000000000000000000001", "00000000000000b1", T0.AddMinutes(1), 100, service: "web", host: "b"),
                Span("e0000000000000000000000000000001", "00000000000000a1", T0.AddMinutes(1), 40, parent: "00000000000000b1", service: "api", host: "a"),
                Span("e0000000000000000000000000000002", "00000000000000b2", T0.AddMinutes(2), 100, service: "web", host: "a"),
            },
            new[]
            {
                Span("e0000000000000000000000000000002", "00000000000000a2", T0.AddMinutes(2), 999, parent: "00000000000000b2", service: "api", host: "b"),
                Span("e0000000000000000000000000000002", "00000000000000a2", T0.AddMinutes(2), 20, parent: "00000000000000b2", service: "api", host: "a")
                    with { IngestedAt = T0.AddDays(1) },
            });
        var range = new ServiceMapQuery { From = T0, To = T0.AddHours(1) };
        static string Map(ServiceMap map) =>
            string.Join(", ", map.Nodes.Select(n => $"{n.Name} {n.Stats?.Requests}"))
            + " | " + string.Join(", ", map.Edges.Select(e => $"{e.Source}->{e.Target} {e.Stats.Requests}"));

        Assert.Equal("api 2, web 2 | web->api 2", Map(await data.Traces.GetServiceMapAsync(range, Ct)));
        var traces = new ScopedTraceQuery(data.Traces, new FixedAccessScope(AccessScope.Of([new AccessRule(1, "Host a", "@Resource.host = 'a'", [])])));
        // e1's api span has no parent the scope allows: an entry from no one; its web span isn't counted.
        var map = await traces.GetServiceMapAsync(range, Ct);
        Assert.Equal("api 2, web 1 | web->api 1", Map(map));
        // e2's api span: its first allowed copy (20 ms, not the 999 ms one on host b stored before it); e1's 40 ms.
        Assert.Equal(30e6, map.Nodes.Single(n => n.Name == "api").Stats!.P50Ns, 1e3);

        // A scope nothing matches: an empty map. One hiding an attribute the map is named by: refused.
        var none = new ScopedTraceQuery(data.Traces, new FixedAccessScope(AccessScope.Of([new AccessRule(2, "Nobody", "@Service = 'nobody'", [])])));
        Assert.Equal(" | ", Map(await none.GetServiceMapAsync(range, Ct)));
        var noPeers = new ScopedTraceQuery(data.Traces, new FixedAccessScope(AccessScope.Of([new AccessRule(3, "No peers", "@Resource.host = 'a'", ["`peer.service`"])])));
        await Assert.ThrowsAsync<AccessDeniedException>(() => noPeers.GetServiceMapAsync(range, Ct));
    }

    [Fact]
    public async Task Scoped_service_map_measures_a_call_by_its_client_span_when_the_answer_is_hidden()
    {
        // web's GET /checkout (host a) over its client span naming peer.service api (host a), answered by api's failed span (host b).
        var data = await Backend.DatasetAsync("access-service-map-calls", new[]
        {
            Span("f0000000000000000000000000000001", "00000000000000c0", T0.AddMinutes(1), 100, service: "web"),
            Span("f0000000000000000000000000000001", "00000000000000c1", T0.AddMinutes(1), 80, parent: "00000000000000c0", name: "GET api", service: "web", kind: SpanKinds.Client)
                with { Attributes = new Dictionary<string, JsonElement> { ["peer.service"] = JsonSerializer.SerializeToElement("api") } },
            Span("f0000000000000000000000000000001", "00000000000000c2", T0.AddMinutes(1), 30, parent: "00000000000000c1", service: "api", status: SpanStatuses.Error, host: "b"),
        });
        var range = new ServiceMapQuery { From = T0, To = T0.AddHours(1) };
        static string Map(ServiceMap map) =>
            string.Join(", ", map.Nodes.Select(n => $"{n.Name} {n.Stats?.Requests}/{n.Stats?.Errors}"))
            + " | " + string.Join(", ", map.Edges.Select(e => $"{e.Source}->{e.Target} {e.Stats.Requests}/{e.Stats.Errors} {e.Stats.P50Ns / 1e6:0}ms"));
        Task<ServiceMap> MapAsync(string filter) =>
            new ScopedTraceQuery(data.Traces, new FixedAccessScope(AccessScope.Of([new AccessRule(1, "Scope", filter, [])]))).GetServiceMapAsync(range, Ct);

        // The api span answers the call: the edge is its numbers.
        Assert.Equal("api 1/1, web 1/0 | web->api 1/1 30ms", Map(await data.Traces.GetServiceMapAsync(range, Ct)));
        // Hidden, the call is to what the client span names, measured by it, as for a service that sends no spans.
        Assert.Equal("api 1/0, web 1/0 | web->api 1/0 80ms", Map(await MapAsync("@Resource.host = 'a'")));
        // Scopes on other columns the map reads (a policy reads only what events and spans both have).
        Assert.Equal("api 1/1 | ", Map(await MapAsync("@Service = 'api'")));
        Assert.Equal("api 1/0, web 1/0 | web->api 1/0 80ms", Map(await MapAsync("@SpanId != '00000000000000c2'")));
    }

    // A trace with an api span over a db span (an error), and one of a db span alone.
    private Task<Dataset> AccessTracesAsync() => Backend.DatasetAsync("access-traces",
        new[] { Span(TraceA, "0000000000000001", T0, 400, service: "api"), Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2, service: "db") },
        new[] { Span(TraceA, "0000000000000002", T0.AddMilliseconds(10), 100, parent: "0000000000000001", name: "SELECT orders", service: "db", status: SpanStatuses.Error) });

    private static LogEvent AccessEvent(int n, string service, string message, string attributes, string host)
    {
        using var json = JsonDocument.Parse(attributes);
        return new LogEvent
        {
            Id = Guid.Parse($"ac000000-0000-0000-0000-{n:D12}"),
            Timestamp = AccessT0.AddMinutes(n),
            IngestedAt = AccessT0,
            Level = LogLevels.Information,
            Message = message,
            MessageTemplate = message,
            TemplateHash = (uint)n,
            Service = service,
            Attributes = json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
            Resource = new Dictionary<string, string> { ["host"] = host, ["region"] = "eu" },
        };
    }
}
