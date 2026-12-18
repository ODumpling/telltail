using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Traces;
using TellTail.Server;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>The service map (<c>GET /api/traces/service-map</c>): edges, nodes and their numbers from stored spans.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private const string TraceC = "11111111111111111111111111111111";
    private const string TraceD = "22222222222222222222222222222222";
    private const string TraceE = "33333333333333333333333333333333";
    private const string TraceF = "44444444444444444444444444444444";

    private static string MapRange => $"from={Uri.EscapeDataString(T0.ToString("O"))}&to={Uri.EscapeDataString(T0.AddHours(1).ToString("O"))}";

    [Fact]
    public async Task The_service_map_derives_edges_and_nodes_from_parent_and_child_spans()
    {
        var data = await ServiceMapDatasetAsync();

        var since = data.Traces is ClickHouseEventStore ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
        var map = await ServiceMapAsync(data, MapRange);

        Assert.False(map.Truncated);
        Assert.Equal((T0, T0.AddHours(1)), (map.From, map.To));
        Assert.Equal(
            [
                "frontend -> service:checkout 3/1",
                "checkout -> database:postgresql 1/0",
                "checkout -> external:api.example.com 1/1",
                "checkout -> messaging:kafka 1/0",
                "(none) -> service:checkout 1/0",
                "frontend -> service:payments 1/0",
            ],
            map.Edges.Select(e => $"{e.Source ?? "(none)"} -> {e.TargetKind}:{e.Target} {e.Stats.Requests}/{e.Stats.Errors}"));
        Assert.Equal(
            [
                "service:checkout 5/1",
                "service:frontend 2/0",
                "database:postgresql 1/0",
                "external:api.example.com 1/1",
                "messaging:kafka 1/0",
                "service:(none) 1/0",
                "service:payments 1/0",
            ],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name ?? "(none)"} {n.Stats?.Requests}/{n.Stats?.Errors}"));

        // Latency is the entry (server) span's: 60, 90 and 120 ms on frontend -> checkout, interpolated between ranks.
        var call = map.Edges[0].Stats;
        Assert.Equal(90e6, call.P50Ns, 1);
        Assert.Equal(117e6, call.P95Ns, 1);
        Assert.Equal(119.4e6, call.P99Ns, 1);
        // Of a call to something that sends no spans, the client span's.
        Assert.Equal(20e6, map.Edges[1].Stats.P50Ns, 1);
        // A node's: its entry spans (10, 40, 60, 90, 120 ms), whether or not their parent is stored.
        var checkout = map.Nodes[0].Stats!;
        Assert.Equal((60e6, 114e6), (checkout.P50Ns, checkout.P95Ns), new TupleTolerance(1));

        // ClickHouse: the same map when the aggregations spill to disk (the window's sort is asked to as well, but its
        // limit is divided across the query's streams, so 1 byte is 0 in each, which is off: only its settings are
        // checked here, and The_service_map_of_thousands_of_calls_is_the_same_when_its_window_sort_spills checks that it spills).
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            var spillBytes = clickHouse.ServiceMapSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.ServiceMapSpillBytes = 1;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                Assert.Equal(JsonSerializer.Serialize(map), JsonSerializer.Serialize(await ServiceMapAsync(data, MapRange)));
            }
            finally
            {
                clickHouse.ServiceMapSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            // The rerun spilled (it compares results only, so it would pass with nothing spilled): its one query set the
            // sort's settings too and wrote aggregation parts to disk.
            var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, spillBytes: 1, expected: 1, Ct));
            Assert.True(spill.SortBytes == 1 && spill.SortByBytesAlone && spill.SmallSortBlocks && spill.AggregationParts > 0, spill.ToString());

            await ClickHouseQueryLog.ReportServiceMapAsync(data, since, "the conformance map, then spilling", Ct);
        }
    }

    [Fact]
    public async Task The_service_map_of_thousands_of_calls_is_the_same_when_its_window_sort_spills()
    {
        // 2,000 frontend requests each calling checkout (one in ten failing, 10 to 59 ms): 6,000 spans, which the window
        // sorts as 10,000 rows (each span under its own key, and a child under its parent's too).
        const int traces = 2000;
        var data = Backend.New();
        await Backend.SeedAsync(data, Enumerable.Range(1, traces).SelectMany(i =>
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            var start = T0.AddMilliseconds(i);
            return new[]
            {
                Span(trace, "0000000000000001", start, 100, service: "frontend"),
                Span(trace, "0000000000000002", start, 80, parent: "0000000000000001", service: "frontend", kind: SpanKinds.Client),
                Span(trace, "0000000000000003", start, 10 + (i % 50), parent: "0000000000000002", service: "checkout",
                    status: i % 10 == 0 ? SpanStatuses.Error : SpanStatuses.Unset),
            };
        }).ToArray());

        var map = await ServiceMapAsync(data, MapRange);

        Assert.Equal(["frontend -> service:checkout 2000/200"],
            map.Edges.Select(e => $"{e.Source} -> {e.TargetKind}:{e.Target} {e.Stats.Requests}/{e.Stats.Errors}"));
        Assert.Equal(["service:checkout 2000/200", "service:frontend 2000/0"],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name} {n.Stats?.Requests}/{n.Stats?.Errors}"));
        // 40 calls each of 10 to 59 ms: the median is between 34 and 35 ms.
        Assert.Equal(34.5e6, map.Edges[0].Stats.P50Ns, 1);

        // ClickHouse: the same map when the window's sort spills to disk. Its limit is divided across the query's
        // streams (one per thread), so at 64 KiB each stream still has a limit (1 byte would be 0, which is off), and
        // the window's rows (10,000 of over a dozen columns, well over 64 KiB) pass it in every stream. A two-level
        // aggregation below the window hands it many small blocks rather than one per stream, so a stream may spill
        // more than once.
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            const long sortSpillBytes = 64 * 1024;
            var spillBytes = clickHouse.ServiceMapSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.ServiceMapSpillBytes = sortSpillBytes;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                Assert.Equal(JsonSerializer.Serialize(map), JsonSerializer.Serialize(await ServiceMapAsync(data, MapRange)));
            }
            finally
            {
                clickHouse.ServiceMapSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            // The sort wrote parts to disk, though the query used nowhere near the server's memory: it set the sort's
            // limit and turned off the wait for a ratio of the server's memory (max_bytes_ratio_before_external_sort; a
            // server without that setting, before ClickHouse 24.12, spills at the limit alone), in small blocks (#321).
            var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, sortSpillBytes, expected: 1, Ct));
            Assert.True(spill.SortParts > 0, spill.ToString());
            Assert.True(spill.SortBytes == sortSpillBytes && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString());
            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} service map, window sort spilling", spill.ToString());
        }
    }

    [Fact]
    public async Task The_service_map_counts_calls_within_a_service_and_calls_out_past_internal_children()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            new[]
            {
                Span(TraceC, "0000000000000001", T0.AddSeconds(10), 100, service: "shop", kind: SpanKinds.Server),
                // A call to payments, which sends no spans, with internal children of its own (connecting, resolving).
                WithAttributes(Span(TraceC, "0000000000000002", T0.AddSeconds(10), 50, parent: "0000000000000001", service: "shop", kind: SpanKinds.Client), ("peer.service", "payments")),
                Span(TraceC, "0000000000000003", T0.AddSeconds(10), 5, parent: "0000000000000002", service: "shop", kind: SpanKinds.Internal),
            },
            new[]
            {
                // Shop calling itself: a client span whose child is a server span in the same service.
                WithAttributes(Span(TraceC, "0000000000000004", T0.AddSeconds(11), 30, parent: "0000000000000001", service: "shop", kind: SpanKinds.Client), ("server.address", "shop.internal")),
                Span(TraceC, "0000000000000005", T0.AddSeconds(11), 20, parent: "0000000000000004", service: "shop", kind: SpanKinds.Server),
                Span(TraceC, "0000000000000006", T0.AddSeconds(11), 2, parent: "0000000000000005", service: "shop", kind: SpanKinds.Internal),
                // A span that names itself as its parent is a root.
                Span(TraceD, "0000000000000007", T0.AddSeconds(12), 10, parent: "0000000000000007", service: "loner", kind: SpanKinds.Server),
            });

        var map = await ServiceMapAsync(data, MapRange);

        Assert.Equal(
            ["shop -> service:payments 1 50", "shop -> service:shop 1 20"],
            map.Edges.Select(e => $"{e.Source} -> {e.TargetKind}:{e.Target} {e.Stats.Requests} {e.Stats.P50Ns / 1e6}"));
        // Shop's root and the server span of its call to itself.
        Assert.Equal(
            ["service:shop 2", "service:loner 1", "service:payments 1"],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name} {n.Stats?.Requests}"));
    }

    [Fact]
    public async Task The_service_map_counts_nested_client_spans_once_and_names_calls_by_string_attributes_only()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            new[]
            {
                // A database client span inside another (an SDK's span around the driver's): one call.
                Span(TraceC, "0000000000000001", T0.AddSeconds(10), 100, service: "shop", kind: SpanKinds.Server),
                WithAttributes(Span(TraceC, "0000000000000002", T0.AddSeconds(10), 50, parent: "0000000000000001", service: "shop", kind: SpanKinds.Client), ("db.system", "mssql")),
                WithAttributes(Span(TraceC, "0000000000000003", T0.AddSeconds(10), 40, parent: "0000000000000002", service: "shop", kind: SpanKinds.Client), ("db.system", "mssql")),
                // A client span naming orders around one that orders answers: one call, counted by orders' server span.
                Span(TraceD, "0000000000000004", T0.AddSeconds(11), 100, service: "web", kind: SpanKinds.Server),
                WithAttributes(Span(TraceD, "0000000000000005", T0.AddSeconds(11), 60, parent: "0000000000000004", service: "web", kind: SpanKinds.Client), ("peer.service", "orders")),
            },
            new[]
            {
                WithAttributes(Span(TraceD, "0000000000000006", T0.AddSeconds(11), 50, parent: "0000000000000005", service: "web", kind: SpanKinds.Client), ("server.address", "orders.internal")),
                Span(TraceD, "0000000000000007", T0.AddSeconds(11), 40, parent: "0000000000000006", service: "orders", kind: SpanKinds.Server),
                // Attributes that aren't strings name nothing: the first string one does, with its escapes read.
                Span(TraceE, "0000000000000008", T0.AddSeconds(12), 100, service: "api", kind: SpanKinds.Server),
                Span(TraceE, "0000000000000009", T0.AddSeconds(12), 30, parent: "0000000000000008", service: "api", kind: SpanKinds.Client) with
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["peer.service"] = JsonSerializer.SerializeToElement(5),
                        ["db.system.name"] = JsonSerializer.SerializeToElement(true),
                        ["db.system"] = JsonSerializer.SerializeToElement(new[] { "mysql" }),
                        ["messaging.system"] = JsonSerializer.SerializeToElement(new { kafka = "kafka" }),
                        ["server.address"] = JsonSerializer.SerializeToElement("api \"é\" ☃"),
                    },
                },
            });

        var map = await ServiceMapAsync(data, MapRange);

        Assert.Equal(
            ["shop -> database:mssql 1 40", "api -> external:api \"é\" ☃ 1 30", "web -> service:orders 1 40"],
            map.Edges.Select(e => $"{e.Source} -> {e.TargetKind}:{e.Target} {e.Stats.Requests} {e.Stats.P50Ns / 1e6}"));
        Assert.Equal(
            ["database:mssql 1", "external:api \"é\" ☃ 1", "service:api 1", "service:orders 1", "service:shop 1", "service:web 1"],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name} {n.Stats?.Requests}"));
    }

    [Fact]
    public async Task The_service_map_counts_a_call_around_nested_client_spans_that_name_no_target()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            new[]
            {
                // A client span naming stripe around one in its own service naming nothing (only http.url): a call to stripe.
                Span(TraceC, "0000000000000001", T0.AddSeconds(10), 100, service: "shop", kind: SpanKinds.Server),
                WithAttributes(Span(TraceC, "0000000000000002", T0.AddSeconds(10), 50, parent: "0000000000000001", service: "shop", kind: SpanKinds.Client), ("peer.service", "stripe")),
                WithAttributes(Span(TraceC, "0000000000000003", T0.AddSeconds(10), 45, parent: "0000000000000002", service: "shop", kind: SpanKinds.Client), ("http.url", "https://api.stripe.example/v1/charges")),
                // A producer naming rabbitmq around a producer with no attributes: a call to rabbitmq.
                Span(TraceD, "0000000000000004", T0.AddSeconds(11), 100, service: "shop", kind: SpanKinds.Server),
                WithAttributes(Span(TraceD, "0000000000000005", T0.AddSeconds(11), 30, parent: "0000000000000004", service: "shop", kind: SpanKinds.Producer), ("messaging.system", "rabbitmq")),
            },
            new[]
            {
                Span(TraceD, "0000000000000006", T0.AddSeconds(11), 20, parent: "0000000000000005", service: "shop", kind: SpanKinds.Producer),
                // Still counted twice (documented): a client span naming orders around one naming nothing that orders
                // answers, once by the outer client span (60 ms) and once by orders' server span (40 ms).
                Span(TraceE, "0000000000000007", T0.AddSeconds(12), 100, service: "web", kind: SpanKinds.Server),
                WithAttributes(Span(TraceE, "0000000000000008", T0.AddSeconds(12), 60, parent: "0000000000000007", service: "web", kind: SpanKinds.Client), ("peer.service", "orders")),
                Span(TraceE, "0000000000000009", T0.AddSeconds(12), 50, parent: "0000000000000008", service: "web", kind: SpanKinds.Client),
                Span(TraceE, "000000000000000a", T0.AddSeconds(12), 40, parent: "0000000000000009", service: "orders", kind: SpanKinds.Server),
            });

        var map = await ServiceMapAsync(data, MapRange);

        Assert.Equal(
            ["web -> service:orders 2 50", "shop -> messaging:rabbitmq 1 30", "shop -> service:stripe 1 50"],
            map.Edges.Select(e => $"{e.Source} -> {e.TargetKind}:{e.Target} {e.Stats.Requests} {e.Stats.P50Ns / 1e6}"));
        Assert.Equal(
            ["service:orders 2", "service:shop 2", "messaging:rabbitmq 1", "service:stripe 1", "service:web 1"],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name} {n.Stats?.Requests}"));
    }

    [Fact]
    public async Task The_service_map_counts_nested_calls_once_by_the_name_they_call()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            new[]
            {
                // A client span naming payments with an internal child and a database client child: a call to redis only.
                Span(TraceC, "0000000000000001", T0.AddSeconds(10), 100, service: "s1", kind: SpanKinds.Server),
                WithAttributes(Span(TraceC, "0000000000000002", T0.AddSeconds(10), 50, parent: "0000000000000001", service: "s1", kind: SpanKinds.Client), ("peer.service", "payments")),
                Span(TraceC, "0000000000000003", T0.AddSeconds(10), 5, parent: "0000000000000002", service: "s1", kind: SpanKinds.Internal),
                WithAttributes(Span(TraceC, "0000000000000004", T0.AddSeconds(10), 20, parent: "0000000000000002", service: "s1", kind: SpanKinds.Client), ("db.system", "redis")),
                // A producer naming kafka around another that a worker consumes: one call, to the worker.
                Span(TraceD, "0000000000000005", T0.AddSeconds(11), 100, service: "s2", kind: SpanKinds.Server),
                WithAttributes(Span(TraceD, "0000000000000006", T0.AddSeconds(11), 30, parent: "0000000000000005", service: "s2", kind: SpanKinds.Producer), ("messaging.system", "kafka")),
            },
            new[]
            {
                WithAttributes(Span(TraceD, "0000000000000007", T0.AddSeconds(11), 25, parent: "0000000000000006", service: "s2", kind: SpanKinds.Producer), ("messaging.system", "kafka")),
                Span(TraceD, "0000000000000008", T0.AddSeconds(11), 15, parent: "0000000000000007", service: "worker", kind: SpanKinds.Consumer),
                // A client span naming billing with a child without a service (a DNS lookup): a call to billing, not to
                // the spans without a service.
                Span(TraceE, "0000000000000009", T0.AddSeconds(12), 100, service: "s3", kind: SpanKinds.Server),
                WithAttributes(Span(TraceE, "000000000000000a", T0.AddSeconds(12), 40, parent: "0000000000000009", service: "s3", kind: SpanKinds.Client), ("peer.service", "billing")),
                Span(TraceE, "000000000000000b", T0.AddSeconds(12), 3, parent: "000000000000000a", service: null, kind: SpanKinds.Internal),
                // A client span naming orders around one naming only its address, and orders sends no spans: one call to
                // orders (the service), measured by the inner span.
                Span(TraceF, "000000000000000c", T0.AddSeconds(13), 100, service: "web", kind: SpanKinds.Server),
                WithAttributes(Span(TraceF, "000000000000000d", T0.AddSeconds(13), 60, parent: "000000000000000c", service: "web", kind: SpanKinds.Client), ("peer.service", "orders")),
                WithAttributes(Span(TraceF, "000000000000000e", T0.AddSeconds(13), 50, parent: "000000000000000d", service: "web", kind: SpanKinds.Client), ("server.address", "orders.internal")),
            });

        var map = await ServiceMapAsync(data, MapRange);

        Assert.Equal(
            ["s1 -> database:redis 1 20", "s3 -> service:billing 1 40", "web -> service:orders 1 50", "s2 -> service:worker 1 15"],
            map.Edges.Select(e => $"{e.Source} -> {e.TargetKind}:{e.Target} {e.Stats.Requests} {e.Stats.P50Ns / 1e6}"));
        Assert.Equal(
            [
                "database:redis 1", "service:billing 1", "service:orders 1", "service:s1 1", "service:s2 1", "service:s3 1",
                "service:web 1", "service:worker 1",
            ],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name} {n.Stats?.Requests}"));
    }

    [Fact]
    public async Task The_service_map_counts_a_call_without_a_service_as_a_call_from_the_service_around_it()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            new[]
            {
                // A client span naming cache around a database client span without a service: a call from s1 to memcached.
                Span(TraceC, "0000000000000001", T0.AddSeconds(10), 100, service: "s1", kind: SpanKinds.Server),
                WithAttributes(Span(TraceC, "0000000000000002", T0.AddSeconds(10), 50, parent: "0000000000000001", service: "s1", kind: SpanKinds.Client), ("peer.service", "cache")),
                WithAttributes(Span(TraceC, "0000000000000003", T0.AddSeconds(10), 15, parent: "0000000000000002", service: null, kind: SpanKinds.Client), ("db.system", "memcached")),
            },
            new[]
            {
                // One naming only its address, without a service, inside one naming geo: a call from s2 to geo.
                Span(TraceD, "0000000000000004", T0.AddSeconds(11), 100, service: "s2", kind: SpanKinds.Server),
                WithAttributes(Span(TraceD, "0000000000000005", T0.AddSeconds(11), 40, parent: "0000000000000004", service: "s2", kind: SpanKinds.Client), ("peer.service", "geo")),
                WithAttributes(Span(TraceD, "0000000000000006", T0.AddSeconds(11), 12, parent: "0000000000000005", service: null, kind: SpanKinds.Client), ("server.address", "geo.internal")),
                // Under a span without a service, a call without one is still unknown's.
                Span(TraceE, "0000000000000007", T0.AddSeconds(12), 30, service: null, kind: SpanKinds.Server),
                WithAttributes(Span(TraceE, "0000000000000008", T0.AddSeconds(12), 8, parent: "0000000000000007", service: null, kind: SpanKinds.Client), ("db.system", "redis")),
            });

        var map = await ServiceMapAsync(data, MapRange);

        Assert.Equal(
            ["s1 -> database:memcached 1 15", "(none) -> database:redis 1 8", "s2 -> service:geo 1 12"],
            map.Edges.Select(e => $"{e.Source ?? "(none)"} -> {e.TargetKind}:{e.Target} {e.Stats.Requests} {e.Stats.P50Ns / 1e6}"));
        Assert.Equal(
            ["database:memcached 1", "database:redis 1", "service:(none) 1", "service:geo 1", "service:s1 1", "service:s2 1"],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name ?? "(none)"} {n.Stats?.Requests}"));
    }

    [Fact]
    public async Task The_service_map_names_a_call_by_its_address_under_a_client_span_of_another_service()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            new[]
            {
                // s1's client span naming foo around s2's client span naming only its address: s2 calls x.internal, not
                // foo (s1's peer.service names s1's call, not s2's).
                Span(TraceC, "0000000000000001", T0.AddSeconds(10), 100, service: "s1", kind: SpanKinds.Server),
                WithAttributes(Span(TraceC, "0000000000000002", T0.AddSeconds(10), 50, parent: "0000000000000001", service: "s1", kind: SpanKinds.Client), ("peer.service", "foo")),
                WithAttributes(Span(TraceC, "0000000000000003", T0.AddSeconds(10), 20, parent: "0000000000000002", service: "s2", kind: SpanKinds.Client), ("server.address", "x.internal")),
            });

        var map = await ServiceMapAsync(data, MapRange);

        Assert.Equal(
            ["s2 -> external:x.internal 1 20", "s1 -> service:s2 1 20"],
            map.Edges.Select(e => $"{e.Source ?? "(none)"} -> {e.TargetKind}:{e.Target} {e.Stats.Requests} {e.Stats.P50Ns / 1e6}"));
        Assert.Equal(
            ["external:x.internal 1", "service:s1 1", "service:s2 1"],
            map.Nodes.Select(n => $"{n.Kind}:{n.Name ?? "(none)"} {n.Stats?.Requests}"));
    }

    [Fact]
    public async Task The_service_map_defaults_to_the_maximum_range_when_shorter_than_an_hour()
    {
        var data = Backend.New(new Dictionary<string, string> { ["Query:MaxRange"] = "00:30:00" });

        var map = await ServiceMapAsync(data, $"to={Uri.EscapeDataString(T0.AddHours(1).ToString("O"))}");

        Assert.Equal((T0.AddMinutes(30), T0.AddHours(1)), (map.From, map.To));
        var now = await ServiceMapAsync(data, "");
        Assert.Equal(TimeSpan.FromMinutes(30), now.To - now.From);
    }

    [Fact]
    public async Task The_service_map_looks_up_parents_and_children_just_outside_the_range()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            new[]
            {
                // A long request that starts before the range: its call into the range still counts, from frontend.
                Span(TraceC, "0000000000000001", T0.AddMinutes(-2), 300_000, service: "frontend"),
                Span(TraceC, "0000000000000002", T0.AddMinutes(-2), 300_000, parent: "0000000000000001", service: "frontend", kind: SpanKinds.Client),
            },
            new[]
            {
                Span(TraceC, "0000000000000003", T0.AddSeconds(30), 90, parent: "0000000000000002", service: "checkout"),
                // A call at the end of the range whose server span starts after it: answered by a service that sends
                // spans, so not a call to inventory as an uninstrumented peer, and the call itself is outside the range.
                Span(TraceD, "0000000000000004", T0.AddHours(1).AddSeconds(-2), 10, service: "checkout"),
                WithAttributes(Span(TraceD, "0000000000000005", T0.AddHours(1).AddSeconds(-1), 5_000, parent: "0000000000000004", service: "checkout", kind: SpanKinds.Client), ("peer.service", "inventory")),
                Span(TraceD, "0000000000000006", T0.AddHours(1).AddSeconds(1), 3_000, parent: "0000000000000005", service: "inventory"),
            });

        var map = await ServiceMapAsync(data, MapRange);

        var edge = Assert.Single(map.Edges);
        Assert.Equal(("frontend", "checkout", ServiceMapNodeKinds.Service, 1L), (edge.Source, edge.Target, edge.TargetKind, edge.Stats.Requests));
        // Frontend has no entry span in the range (no numbers); checkout has the call and the root at the end.
        Assert.Equal(["service:checkout 2", "service:frontend "], map.Nodes.Select(n => $"{n.Kind}:{n.Name} {n.Stats?.Requests}"));
        // Every node with calls is in the map, so frontend isn't one the limit left out.
        Assert.DoesNotContain(map.Nodes, n => n.Truncated);
    }

    [Fact]
    public async Task The_service_map_caps_nodes_and_edges_and_defaults_to_the_last_hour()
    {
        var data = Backend.New(new Dictionary<string, string> { ["Query:MaxRows"] = "1" });
        await Backend.SeedAsync(data, ServiceMapSpans().ToArray());

        var map = await ServiceMapAsync(data, MapRange);

        Assert.True(map.Truncated);
        // The busiest edge and node, and the edge's other end: the next busiest node, which the store returns past the
        // limit, so with its numbers (ServiceMapTests covers an end without them).
        Assert.Equal([("frontend", "checkout")], map.Edges.Select(e => (e.Source, e.Target)));
        Assert.Equal([("checkout", true, false), ("frontend", true, false)], map.Nodes.Select(n => (n.Name, n.Stats is not null, n.Truncated)));

        // No from: the hour before to (or now).
        var hour = await ServiceMapAsync(data, $"to={Uri.EscapeDataString(T0.AddHours(1).ToString("O"))}");
        Assert.Equal((T0, T0.AddHours(1)), (hour.From, hour.To));
        var now = await ServiceMapAsync(data, "");
        Assert.Equal(TimeSpan.FromHours(1), now.To - now.From);
        Assert.Empty(now.Edges);

        var backwards = await data.Client.GetAsync($"/api/traces/service-map?from={Uri.EscapeDataString(T0.ToString("O"))}&to={Uri.EscapeDataString(T0.ToString("O"))}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, backwards.StatusCode);
        Assert.True((await backwards.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("from", out _));
    }

    private Task<Dataset> ServiceMapDatasetAsync()
    {
        var spans = ServiceMapSpans().ToList();
        // Batches split parents from children, so edges join hot spans with segments (embedded).
        return Backend.DatasetAsync("service-map", spans[..5].ToArray(), spans[5..12].ToArray(), spans[12..].ToArray());
    }

    /// <summary>
    /// frontend → checkout (3 calls, 1 failed), checkout → postgresql (a client span with db.system and no child),
    /// frontend → payments (peer.service), checkout → kafka (a producer), checkout → api.example.com (server.address,
    /// failed), a service-less root → checkout, and spans the map leaves out.
    /// </summary>
    private static IEnumerable<Span> ServiceMapSpans()
    {
        // Trace A: frontend → checkout → postgresql; an internal checkout span is no call.
        yield return Span(TraceA, "000000000000000a", T0, 100, service: "frontend");
        yield return Span(TraceA, "000000000000000b", T0.AddMilliseconds(1), 80, parent: "000000000000000a", service: "frontend", kind: SpanKinds.Client);
        // Outside the range and the margin.
        yield return Span(TraceE, "00000000000000e1", T0.AddMinutes(-10), 50, service: "frontend");
        yield return Span(TraceE, "00000000000000e2", T0.AddMinutes(-10), 50, parent: "00000000000000e1", service: "checkout");
        // A client span calling payments, which sends no spans.
        yield return WithAttributes(Span(TraceB, "000000000000001b", T0.AddSeconds(1), 150, parent: "000000000000001a", service: "frontend", kind: SpanKinds.Client), ("peer.service", "payments"), ("server.address", "payments.internal"));

        yield return Span(TraceA, "000000000000000c", T0.AddMilliseconds(2), 60, parent: "000000000000000b", service: "checkout");
        yield return WithAttributes(Span(TraceA, "000000000000000d", T0.AddMilliseconds(3), 20, parent: "000000000000000c", service: "checkout", kind: SpanKinds.Client), ("db.system", "postgresql"), ("server.address", "db.internal"));
        yield return Span(TraceA, "000000000000000e", T0.AddMilliseconds(4), 5, parent: "000000000000000c", service: "checkout", kind: SpanKinds.Internal);
        // Trace B: frontend → checkout (failed).
        yield return Span(TraceB, "000000000000001a", T0.AddSeconds(1), 200, service: "frontend");
        yield return Span(TraceB, "000000000000001c", T0.AddSeconds(1), 130, parent: "000000000000001a", service: "frontend", kind: SpanKinds.Client);
        yield return Span(TraceB, "000000000000001d", T0.AddSeconds(1), 120, parent: "000000000000001c", service: "checkout", status: SpanStatuses.Error);
        // Trace C: checkout called by something that sends no spans; a producer and two client spans.
        yield return Span(TraceC, "000000000000002a", T0.AddSeconds(2), 40, parent: "00000000000000ff", service: "checkout");

        yield return WithAttributes(Span(TraceC, "000000000000002b", T0.AddSeconds(2), 5, parent: "000000000000002a", service: "checkout", kind: SpanKinds.Producer), ("messaging.system", "kafka"));
        yield return WithAttributes(Span(TraceC, "000000000000002c", T0.AddSeconds(2), 30, parent: "000000000000002a", service: "checkout", kind: SpanKinds.Client, status: SpanStatuses.Error), ("server.address", "api.example.com"), ("db.system", ""));
        // Nothing names what it calls.
        yield return WithAttributes(Span(TraceC, "000000000000002d", T0.AddSeconds(2), 30, parent: "000000000000002a", service: "checkout", kind: SpanKinds.Client), ("server.port", "443"));
        // Trace D: a root without a service calls checkout.
        yield return Span(TraceD, "000000000000003a", T0.AddSeconds(3), 10, service: null);
        yield return Span(TraceD, "000000000000003b", T0.AddSeconds(3), 10, parent: "000000000000003a", service: "checkout");
        // Trace F: a long frontend request from before the range calls checkout in the range.
        yield return Span(TraceF, "000000000000004a", T0.AddMinutes(-2), 300_000, service: "frontend");
        yield return Span(TraceF, "000000000000004b", T0.AddSeconds(5), 90, parent: "000000000000004a", service: "checkout");
        // Resent with another service, status and duration: counts once, as first stored.
        yield return Span(TraceB, "000000000000001d", T0.AddSeconds(1), 1, parent: "000000000000001c", service: "other") with { IngestedAt = T0.AddMinutes(1) };
    }

    private static Span WithAttributes(Span span, params (string Key, string Value)[] attributes) =>
        span with { Attributes = attributes.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)) };

    private static async Task<TraceEndpoints.ServiceMapDto> ServiceMapAsync(Dataset data, string query)
    {
        var response = await data.Client.GetAsync($"/api/traces/service-map?{query}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TraceEndpoints.ServiceMapDto>(Ct))!;
    }

    private sealed class TupleTolerance(double tolerance) : IEqualityComparer<(double, double)>
    {
        public bool Equals((double, double) x, (double, double) y) =>
            Math.Abs(x.Item1 - y.Item1) <= tolerance && Math.Abs(x.Item2 - y.Item2) <= tolerance;

        public int GetHashCode((double, double) obj) => 0;
    }
}
