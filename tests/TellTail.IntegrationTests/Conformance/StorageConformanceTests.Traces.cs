using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;
using TellTail.Server;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>Traces (OTLP ingest, the waterfall, the trace list) and alert rules, which run on the stored data.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    private const string TraceA = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string TraceB = "0af7651916cd43dd8448eb211c80319c";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Otlp_traces_over_http_and_grpc_are_stored_with_every_field(bool grpc)
    {
        var data = Backend.New();
        var traceId = OtlpTraceTests.NewTraceId();
        if (grpc)
        {
            var response = await OtlpGrpcTests.Invoker(data.Server).AsyncUnaryCall(OtlpGrpc.ExportTraces, null, new(cancellationToken: Ct), OtlpTraceTests.Request(traceId));
            Assert.Null(response.PartialSuccess);
        }
        else
        {
            var response = await data.Server.CreateClient().PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var trace = (await data.Client.GetFromJsonAsync<TraceDto>($"/api/traces/{traceId.ToUpperInvariant()}", Ct))!;

        Assert.Equal((traceId, false), (trace.TraceId, trace.Truncated));
        Assert.Equal(["GET /orders/{id}", "SELECT orders"], trace.Spans.Select(s => s.Name));
        var (root, child) = (trace.Spans[0], trace.Spans[1]);
        Assert.Equal((null, root.SpanId), (root.ParentSpanId, child.ParentSpanId));
        Assert.Equal(("Server", "Error", "boom", "Client"), (root.Kind, root.Status, root.StatusMessage, child.Kind));
        Assert.Equal(("checkout", "prod"), (root.Service, root.Environment));
        Assert.Equal((T0, 250_000_000L), (root.Start, root.DurationNs));
        Assert.Equal("/orders/{id}", root.Attributes["http.route"].GetString());
        var exception = Assert.Single(root.Events);
        Assert.Equal(("exception", T0.AddMilliseconds(200), "boom"), (exception.Name, exception.Timestamp, exception.Attributes["exception.message"].GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await data.Client.GetAsync($"/api/traces/{OtlpTraceTests.NewTraceId()}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Stores_every_span_field()
    {
        var data = Backend.New();
        var span = Span(TraceA, "00f067aa0ba902b7", T0.AddTicks(1234567), 2, parent: "53995c3f42cd8ad8", status: SpanStatuses.Error) with
        {
            StatusMessage = "boom",
            Environment = "prod",
            IngestedAt = T0.AddTicks(7654321),
            Events = [new SpanEvent("exception", T0.AddTicks(5), new Dictionary<string, JsonElement> { ["exception.type"] = JsonSerializer.SerializeToElement("Boom") })],
            Links = [new SpanLink(TraceB, "b7ad6b7169203331", new Dictionary<string, JsonElement> { ["n"] = JsonSerializer.SerializeToElement(1) })],
            ApiKeyId = 7,
        };
        await Backend.SeedAsync(data, new[] { span });

        var stored = Assert.Single(await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct));

        // Times are kept to the microsecond.
        var expected = span with { Start = T0.AddTicks(1234560), IngestedAt = T0.AddTicks(7654320) };
        Assert.Equal(SpanKey(expected), SpanKey(stored));
        Assert.Empty(await data.Traces.GetTraceAsync(TraceB, cancellationToken: Ct));
    }

    [Fact]
    public async Task A_trace_across_batches_is_ordered_by_start_with_duplicates_once()
    {
        var data = Backend.New();
        var root = Span(TraceA, "0000000000000001", T0, 10);
        var child = Span(TraceA, "0000000000000002", T0.AddMilliseconds(5), 1, parent: root.SpanId);
        var late = Span(TraceA, "0000000000000003", T0.AddMilliseconds(1), 1, parent: root.SpanId);

        // A span stored twice (a retried export) is returned once: the first ingested.
        await Backend.SeedAsync(data,
            new[] { child, Span(TraceB, "0000000000000009", T0, 1) },
            new[] { root },
            new[] { late, child with { IngestedAt = T0.AddMinutes(1), Name = "retried" } });

        Assert.Equal(["0000000000000001", "0000000000000003", "0000000000000002"], (await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct)).Select(s => s.SpanId));
        Assert.Equal(child.Name, (await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct))[2].Name);
        Assert.Equal([root.SpanId, late.SpanId], (await data.Traces.GetTraceAsync(TraceA, limit: 2, Ct)).Select(s => s.SpanId));
    }

    [Fact]
    public async Task Traces_are_summarized_newest_first()
    {
        var data = Backend.New();
        // Child first: the root is the parentless span, not the earliest stored.
        await Backend.SeedAsync(data,
            new[] { Span(TraceA, "0000000000000002", T0.AddMilliseconds(10), 100, parent: "0000000000000001", name: "SELECT orders", service: "db", status: SpanStatuses.Error) },
            new[] { Span(TraceA, "0000000000000001", T0, 400, service: "api"), Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2, service: "api") });

        var list = await ListTracesAsync(data, "");

        Assert.False(list.Truncated);
        Assert.Equal([TraceB, TraceA], list.Traces.Select(t => t.TraceId));
        var summary = list.Traces[1];
        Assert.Equal(("GET /orders", "api", 2, 1, true), (summary.RootName, summary.RootService, summary.SpanCount, summary.ErrorCount, summary.HasRoot));
        Assert.Equal((T0, 400_000_000L), (summary.Start, summary.DurationNs));
        Assert.Equal(("GET /orders", 1, 0), (list.Traces[0].RootName, list.Traces[0].SpanCount, list.Traces[0].ErrorCount));
    }

    [Theory]
    [InlineData("@Service = 'db'", "slow")]
    [InlineData("@Status = 'error'", "slow")]
    [InlineData("@Duration > 50", "slow")]
    [InlineData("@Duration <= 5", "fast")]
    [InlineData("@Kind = 'client'", "slow")]
    [InlineData("@Status in ['error', 'ok']", "slow")]
    [InlineData("@Duration in [2, 100]", "fast,slow")]
    [InlineData("@Service not in ['api']", "slow")]
    [InlineData("`http.route` = '/health'", "fast")]
    [InlineData("'health'", "fast")]
    [InlineData("@Name like 'GET%'", "fast,slow")]
    [InlineData("@Resource.host = 'b'", "fast")]
    [InlineData("@TraceId = '0af7651916cd43dd8448eb211c80319c'", "fast")]
    [InlineData("@SpanId = '0000000000000002' and @Timestamp > '2026-12-03T12:00:00Z'", "slow")]
    [InlineData("not has(@Environment) and @Duration < 3", "fast")]
    [InlineData("@Duration * 1000 > 50000", "slow")]
    [InlineData("@Duration % 50 = 0 and @Duration / 2 = 50", "slow")]
    [InlineData("@Resource.host != @Service and @Duration < 10", "fast")]
    [InlineData("if @Kind = 'client' then @Duration else 0 > 50", "slow")]
    [InlineData("@Duration - 2 = 0 and `http.route` = '/health'", "fast")]
    [InlineData("starts_with(@Name, 'GET')", "fast,slow")]
    [InlineData("ends_with(lower(@Name), 'health')", "fast")]
    [InlineData("length(@Name) = 13", "slow")]
    [InlineData("index_of(@Name, 'health') = 5 and @Timestamp > now() - 36525d", "fast")]
    [InlineData("hour_of_day(@Timestamp) = 12 and day_of_week(@Timestamp) = 4 and upper(@Service) = 'DB'", "slow")]
    [InlineData("typeof(`http.route`) = 'string' and substring(`http.route`, 1, 3) = 'hea'", "fast")]
    public async Task Trace_filters_match_traces_with_any_matching_span(string filter, string expected)
    {
        var data = await Backend.DatasetAsync("trace-filters",
            new[] { Span(TraceA, "0000000000000001", T0, 400, name: "GET /orders", service: "api") },
            new[]
            {
                Span(TraceA, "0000000000000002", T0.AddMilliseconds(10), 100, parent: "0000000000000001", name: "SELECT orders", service: "db", status: SpanStatuses.Error, kind: SpanKinds.Client),
                Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2, name: "GET /health", service: "api", route: "/health", host: "b"),
            });
        var ids = new Dictionary<string, string> { ["slow"] = TraceA, ["fast"] = TraceB };

        var list = await ListTracesAsync(data, filter);

        Assert.Equal(expected.Split(',').Select(k => ids[k]), list.Traces.Select(t => t.TraceId));
    }

    [Theory]
    [InlineData("2026-12-03T12:00:01Z", "slow")]
    [InlineData("2026-12-03T12:00:06Z", "fast")]
    public async Task Now_in_a_trace_filter_is_the_time_the_search_gives(string now, string expected)
    {
        var data = await Backend.DatasetAsync("trace-now",
            new[] { Span(TraceA, "0000000000000001", T0, 400) },
            new[] { Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2) });
        var ids = new Dictionary<string, string> { ["slow"] = TraceA, ["fast"] = TraceB };

        var traces = await data.Traces.ListTracesAsync(
            new TraceSearch { Filter = TqlParser.Parse("@Timestamp > now() - 2s and @Timestamp <= now()", TqlTarget.Spans), Now = DateTimeOffset.Parse(now, CultureInfo.InvariantCulture) }, Ct);

        Assert.Equal([ids[expected]], traces.Select(t => t.TraceId));
    }

    [Fact]
    public async Task A_trace_range_beyond_the_times_spans_can_have_reaches_every_trace()
    {
        var data = await Backend.DatasetAsync("trace-now",
            new[] { Span(TraceA, "0000000000000001", T0, 400) },
            new[] { Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2) });

        var traces = await data.Traces.ListTracesAsync(
            new TraceSearch { From = DateTimeOffset.Parse("1950-01-01T00:00:00Z", CultureInfo.InvariantCulture), To = DateTimeOffset.Parse("2200-01-01T00:00:00Z", CultureInfo.InvariantCulture) }, Ct);

        Assert.Equal(new[] { TraceA, TraceB }.Order(), traces.Select(t => t.TraceId).Order());
    }

    [Theory]
    [MemberData(nameof(TraceFiltersAtTheLimit))]
    public async Task Trace_filters_at_the_length_limit_run_on_the_store(string filter, string expected, bool heavy, bool oldAnalyzer)
    {
        // The issue's shapes (#197), filled up to the length limit, and the heaviest ones (#210): a=b, which reads both
        // attributes as every type, modulo chains, the most syntax tree per character, and nested array matches; and others
        // on either side of ClickHouse's heavy filters (TraceFilterWeight). On ClickHouse, the test output (and a GitHub
        // Actions job summary) reports the time each took on the server.
        Assert.True(filter.Length <= TqlParser.MaxLength);
        Assert.Equal((heavy, oldAnalyzer), TraceFilterWeight(filter));
        var data = await TraceLimitDatasetAsync();
        var ids = new Dictionary<string, string> { ["slow"] = TraceA, ["fast"] = TraceB };

        var (list, sent) = await ListTracesSentAsync(data, filter);

        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(k => ids[k]).Order(), list.Traces.Select(t => t.TraceId).Order());
        await AssertTraceSearchSentAsync(data, filter, sent, report: true);
    }

    // Each filter, what it finds, and whether it is heavy and asks for the old analyzer.
    public static TheoryData<string, string, bool, bool> TraceFiltersAtTheLimit() => new()
    {
        // Each path read once: light up to 257 KiB of SQL.
        { UpToTheLimit(i => $"a{i} = {i}"), "", false, false },
        { UpToTheLimit(i => $"a{i} in [0, 1, null]"), "fast,slow", false, false }, // null matches the missing attributes
        // One path read hundreds of times: light under 256 KiB (133 KiB) ...
        { UpToTheLimit(_ => "`http.route`=@Name"), "", false, false },
        { UpToTheLimit(_ => "`http.route`!=@Name"), "fast,slow", false, false },
        // ... heavy from it (318 KiB).
        { UpToTheLimit(i => $"a = {i}"), "fast,slow", true, true },
        // Heavy at 515.8 KiB, reading most paths twice.
        { UpToTheLimit(i => $"a{i} > a{i + 1}"), "", true, false },
        { UpToTheLimit(_ => "a=b"), "slow", true, true },
        { ModuloChains, "fast", true, true }, // every a % a % ... is 0
        { UpToTheLimit(_ => "a[*][?].b[*][?]=1"), "", true, true }, // a is no array
        // Shorter modulo chains, 9 copies (1,175 characters, 499 KiB of SQL) and 5 (277 KiB).
        { ModuloChainCopies(9), "fast", true, true },
        { ModuloChainCopies(5), "fast", true, true },
        // Chains up to the limit over paths the spans lack, cycling so that copies differ: over 4 (5 paths with b, the most
        // that asks for the old analyzer) and over 17 (past 100 s on the old analyzer on 25.8).
        { ModuloChainsOver(4), "", true, true },
        { ModuloChainsOver(17), "", true, false },
    };

    // copies of a % a % ... % a = b (63 reads each, as ModuloChains repeats up to the length limit).
    private static string ModuloChainCopies(int copies) =>
        string.Join(" or ", Enumerable.Repeat(string.Join("%", Enumerable.Repeat("a", 63)) + "=b", copies));

    // a0 % a1 % ... = b chains (63 reads each) up to the length limit, cycling through paths a0 to a{paths - 1}.
    private static string ModuloChainsOver(int paths) =>
        UpToTheLimit(c => string.Join("%", Enumerable.Range(0, 63).Select(i => $"a{((c * 63) + i) % paths}")) + "=b");

    /// <summary>
    /// The server takes the old analyzer's setting, or refuses it in a way the trace search recognizes, and then runs the
    /// search again without it (#210; ClickHouse 26.9 refuses it): any other answer would fail every heavy search of few
    /// paths there. The answer is reported.
    /// </summary>
    [Fact]
    public async Task The_server_takes_the_old_analyzer_or_refuses_it_as_trace_searches_expect()
    {
        var data = await TraceLimitDatasetAsync();
        Assert.SkipUnless(data.Traces is ClickHouseEventStore, "The old analyzer is ClickHouse's.");

        var refusal = await ClickHouseQueryLog.OldAnalyzerRefusalAsync(data, Ct);

        ClickHouseQueryLog.Note(
            $"ClickHouse {await ClickHouseQueryLog.VersionAsync(data, Ct)} asked for the old analyzer",
            refusal is null ? "taken" : $"refused: code {refusal.ErrorCode}: {refusal.Message}");
        Assert.True(refusal is null || ClickHouseEventStore.RejectsOldAnalyzer(refusal), refusal?.Message);
    }

    [Fact]
    public async Task The_ClickHouse_store_takes_first_copies_and_spills_aggregations_as_its_server_does_best()
    {
        // Read from the server's settings at open (#321): LIMIT 1 BY streams over sorted input from 26.8
        // (optimize_limit_by_in_order), and aggregations measure their own size from 26.9 (use_aggregation_memory_tracker,
        // which 26.8 has, off).
        var data = Backend.New();
        Assert.SkipUnless(data.Traces is ClickHouseEventStore, "First copies and spilled aggregations are ClickHouse's.");
        var clickHouse = (ClickHouseEventStore)data.Traces;
        var version = await ClickHouseQueryLog.VersionAsync(data, Ct);

        Assert.Equal((version >= new Version(26, 8), version < new Version(26, 9)), (clickHouse.LimitByInOrder, clickHouse.SpillAggregationsByKeys));
    }

    /// <summary>
    /// What a heavy filter's candidates cost (every trace with a span in range, #210), reported: heavy filters that find
    /// one trace of <see cref="DenseTraces"/> in range, against the range without a filter and light filters as
    /// selective. Each finds its trace.
    /// </summary>
    [Fact]
    public async Task Selective_heavy_trace_filters_over_a_range_dense_with_traces_find_their_trace()
    {
        Assert.SkipUnless(Backend is ClickHouseBackend, "Heavy trace filters are ClickHouse's.");
        const string target = "f0000000000000000000000000000001";
        var spans = new List<Span>();
        for (var i = 1; i <= DenseTraces; i++)
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            var root = Span(trace, "0000000000000001", T0.AddMilliseconds(i), 10) with { Attributes = Attributes(("a", i), ("b", i + 1)) };
            spans.AddRange([root, Span(trace, "0000000000000002", root.Start.AddMilliseconds(1), 5, parent: root.SpanId, name: "child")]);
        }

        spans.Add(Span(target, "0000000000000001", T0.AddSeconds(5), 10) with { Attributes = Attributes(("a", 7), ("b", 7), ("a0", 2), ("a1", 1)) });
        var data = await Backend.DatasetAsync("trace-dense", TraceLimitSettings, spans.ToArray());
        var range = $"&from={Uri.EscapeDataString(T0.AddMinutes(-1).ToString("O"))}&to={Uri.EscapeDataString(T0.AddHours(1).ToString("O"))}";
        var over = $"over {DenseTraces + 1:N0} traces";

        var (all, allSent) = await ListTracesSentAsync(data, "", range);
        Assert.True(all.Truncated);
        await ClickHouseQueryLog.ReportTraceSearchAsync(data, allSent[^1].Id, "(no filter)", Ct, over);
        foreach (var (filter, heavy) in new[]
        {
            ("a = b", false), (UpToTheLimit(_ => "a=b"), true),
            ("a0 > a1", false), (UpToTheLimit(i => $"a{i} > a{i + 1}"), true),
        })
        {
            Assert.Equal(heavy, IsHeavyTraceFilter(filter));
            var (list, sent) = await ListTracesSentAsync(data, filter, range);
            Assert.Equal([target], list.Traces.Select(t => t.TraceId));
            await AssertTraceSearchSentAsync(data, filter, sent);
            await ClickHouseQueryLog.ReportTraceSearchAsync(data, sent[^1].Id, filter, Ct, over);
        }
    }

    // The traces in range of the dense trace search (a root and a child each), besides the one its filters find.
    private const int DenseTraces = 10_000;

    // A query timeout for the trace filters at the limits: they assert results, and report how long they took (on a
    // runner that varies about two-fold, the heaviest have taken over half of the default 30 seconds on ClickHouse 25.8).
    // Under the 100 s timeouts of the test's HTTP client and of the ClickHouse driver, so a search that runs too long is
    // the server's 503.
    private static readonly Dictionary<string, string> TraceLimitSettings = new() { ["Query:Timeout"] = "00:01:30" };

    /// <summary>
    /// A heavy trace filter (#210: on ClickHouse, written once, one at a time, and, if it reads its paths over and over, before 26.9 on the old
    /// analyzer) finds what it finds alone: each filter here, alone and padded past
    /// <see cref="ClickHouseEventStore.HeavyTraceFilterSql"/> characters of SQL with terms that match nothing, gives the
    /// same summaries, all of them and the first (with its truncation). Over
    /// traces of several spans, one with a span resent with other values (its first copy counts) and one that starts
    /// before the range (a span in range finds it, and it is summarized whole). Values as each type, in arithmetic
    /// (NaN and infinity too), as null, exactly, in arrays (lambdas, which the old analyzer binds wrongly when nested under
    /// one name), built-ins and resource attributes, times relative to now, <c>if</c>, patterns and extracts.
    /// </summary>
    [Theory]
    [InlineData("a = b or b = a", "S")]
    [InlineData("a = 1 or a = 2", "F,S")]
    [InlineData("a = 2 or a = 'x' or a = true", "F")]
    [InlineData("a = 7", "")] // the resent copy only
    [InlineData("a = 9 or a = 8", "W")] // the root before the range, the child in it
    [InlineData("@Duration < 100 and (a = 2 or a = 3)", "F")]
    [InlineData("a % a = 0 and a % 2 = 0", "F,W")]
    [InlineData("typeof(a) = 'number' and a > 1 and a < 3", "F")]
    [InlineData("a = 9007199254740993 or a = 1", "S")]
    [InlineData("has(b) and b = 0 and b != a", "F")]
    [InlineData("items[?] = a or a = 5", "D,S")]
    [InlineData("items[*] = b and b != null", "F")]
    [InlineData("items[*] > 0 and items[?] > 2", "S")]
    [InlineData("m[*][?].b[*][?] = 1", "S")]
    [InlineData("m[?][?].b[?][?] = 2 or m[?][?].b[?][?] = 3", "F")]
    [InlineData("c = null and c in [1, null]", "D,F,S,W")]
    [InlineData("not (a = 1 or a = 2)", "D,S,W")]
    [InlineData("@Service not in ['api', 'web']", "S")]
    [InlineData("@Kind = 'Client' or @Status = 'Error'", "S")]
    [InlineData("not has(@Environment)", "D,F,W")]
    [InlineData("@Resource.host = 'b'", "F")]
    [InlineData("@Resource.host = ''", "D")]
    [InlineData("not has(@Resource.host)", "W")]
    [InlineData("@Timestamp < now() - 1d and @Duration > 100", "S")]
    [InlineData("(if a > 1 then 'big' else 'small') = 'small'", "S")]
    [InlineData("if a > 1 then a * 2 else 0 > 9", "D,W")]
    [InlineData("big * 10 > 1e308", "S")]
    [InlineData("big * 10 - big * 10 = null and has(big)", "S")]
    [InlineData("a / 0 = null and a = 2", "F")]
    [InlineData("`http.route` like '/ord%' or `http.route` ci_contains 'HEALTH'", "F,S")]
    [InlineData("extract(`http.route`, '/([a-z]+)') = 'health'", "F")]
    [InlineData("extract(extract(`http.route`, '/([a-z]+)'), '^(h)') = 'h'", "F")]
    [InlineData("extract(`http.route`, '/(o)(r)') = 'o'", "S")]
    public async Task Heavy_trace_filters_find_what_they_find_alone(string filter, string expected)
    {
        var data = await TraceHeavyDatasetAsync();
        var ids = new Dictionary<string, string> { ["S"] = TraceA, ["F"] = TraceB, ["D"] = TraceDup, ["W"] = TraceWide };
        var padded = $"({filter}) or (z=y";
        while (!IsHeavyTraceFilter(padded + ")"))
        {
            padded += " or z=y";
        }

        padded += ")";
        Assert.False(IsHeavyTraceFilter(filter));
        Assert.True(padded.Length <= TqlParser.MaxLength);
        var range = $"&from={Uri.EscapeDataString(T0.AddMinutes(-1).ToString("O"))}";
        var traces = expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(k => ids[k]).ToList();

        foreach (var limit in new[] { "", "&limit=1" })
        {
            var (alone, aloneSent) = await ListTracesSentAsync(data, filter, range + limit);
            Assert.All(alone.Traces, t => Assert.Equal(HeavySummaries[t.TraceId], t));
            await AssertTraceSearchSentAsync(data, filter, aloneSent);

            // Heavy filters are ClickHouse's (the embedded store runs them as any other, and the padded ones take most of
            // the query timeout on it).
            if (data.Traces is ClickHouseEventStore)
            {
                var (heavy, heavySent) = await ListTracesSentAsync(data, padded, range + limit);
                Assert.Equal(alone.Traces, heavy.Traces);
                Assert.Equal(alone.Truncated, heavy.Truncated);
                await AssertTraceSearchSentAsync(data, padded, heavySent);
            }

            if (limit == "")
            {
                Assert.Equal(traces.Order(), alone.Traces.Select(t => t.TraceId).Order());
                Assert.False(alone.Truncated);
            }
            else
            {
                Assert.Equal(Math.Min(traces.Count, 1), alone.Traces.Count);
                Assert.Equal(traces.Count > 1, alone.Truncated);
            }
        }
    }

    /// <summary>
    /// The filters of <see cref="Expressions_at_the_limits_run_on_the_store"/> that are heavy as trace filters (on attributes
    /// alone), over a trace for each of its events with a span of its attributes: the traces found are those whose event
    /// live tail matches.
    /// </summary>
    [Theory]
    [MemberData(nameof(HeavyTraceExpressions))]
    public async Task Heavy_expressions_at_the_limits_find_the_traces_of_the_events_they_match(string filter)
    {
        var events = FilterCases.LiveEvents;
        var data = await Backend.DatasetAsync("trace-live", TraceLimitSettings,
            events.Select((e, i) => Span($"{i + 1:x32}", "0000000000000001", T0.AddSeconds(i), 1) with { Attributes = e.Attributes }).ToArray());
        var matches = EventPredicate.Compile(TqlParser.Parse(filter), await data.Query.CaseMappingAsync(Ct));

        var (list, sent) = await ListTracesSentAsync(data, filter);

        Assert.Equal(events.Select((e, i) => (e, i)).Where(x => matches(x.e)).Select(x => $"{x.i + 1:x32}").Order(), list.Traces.Select(t => t.TraceId).Order());
        await AssertTraceSearchSentAsync(data, filter, sent, report: true);
    }

    public static TheoryData<string> HeavyTraceExpressions() =>
        new(ExtremeExpressions().Select(row => row.Data).Where(f => !f.Contains('@') && IsHeavyTraceFilter(f)));

    // Whether ClickHouse runs a trace filter as heavy (#210).
    private static bool IsHeavyTraceFilter(string filter) => TraceFilterWeight(filter).Heavy;

    // How ClickHouse runs a trace filter (#210): whether it is heavy, and whether its search asks for the old analyzer.
    private static (bool Heavy, bool OldAnalyzer) TraceFilterWeight(string filter)
    {
        var tql = TqlParser.Parse(filter, TqlTarget.Spans);
        return ClickHouseEventStore.TraceFilterWeight(tql, SqlTranslator.Translate(tql, ClickHouseDialect.Instance, target: TqlTarget.Spans).Sql.Length);
    }

    /// <summary>
    /// Lists traces as <see cref="ListTracesAsync"/> does; on ClickHouse, also gives the id and settings of each trace
    /// search query the store sent for it (more than one when the server refused a setting).
    /// </summary>
    private static async Task<(TraceEndpoints.TraceListDto List, IReadOnlyList<(string Id, IReadOnlyDictionary<string, object> Settings)> Sent)> ListTracesSentAsync(
        Dataset data, string filter, string extra = "")
    {
        var sent = new List<(string, IReadOnlyDictionary<string, object>)>();
        if (data.Traces is not ClickHouseEventStore clickHouse)
        {
            return (await ListTracesAsync(data, filter, extra), sent);
        }

        clickHouse.TraceSearchSent = (id, settings) =>
        {
            lock (sent)
            {
                sent.Add((id, settings));
            }
        };
        // The whole range in one query, as AssertTraceSearchSentAsync counts them (the windows from now, #349, hold none
        // of these traces; Newest_first_trace_pages_are_the_same_read_by_windows_as_over_the_whole_range covers them).
        var windows = clickHouse.TraceSearchWindows;
        clickHouse.TraceSearchWindows = false;
        try
        {
            return (await ListTracesAsync(data, filter, extra), sent);
        }
        finally
        {
            clickHouse.TraceSearchSent = null;
            clickHouse.TraceSearchWindows = windows;
        }
    }

    /// <summary>
    /// On ClickHouse: the trace search asked for the old analyzer exactly when its filter is heavy and reads its paths
    /// over and over (<see cref="ClickHouseEventStore.TraceFilterWeight"/>), and its query (the last one sent, which
    /// finished) ran on it exactly when the server still has it (before 26.9). A server that refuses the setting (26.9)
    /// gets the search again without it, and later searches leave it out (for 5 minutes, which
    /// <c>ClickHouseSpillSettingsTests</c> covers), as does one that refuses the settings that spill the candidates' set
    /// (before 26.10). With <paramref name="report"/>, reports the time it took on the server.
    /// </summary>
    private async Task AssertTraceSearchSentAsync(
        Dataset data, string filter, IReadOnlyList<(string Id, IReadOnlyDictionary<string, object> Settings)> sent, bool report = false)
    {
        if (data.Traces is not ClickHouseEventStore)
        {
            return;
        }

        var asks = TraceFilterWeight(filter).OldAnalyzer;
        var refused = await ClickHouseQueryLog.OldAnalyzerRefusalAsync(data, Ct) is not null;
        Assert.NotEmpty(sent);
        var askedFirst = sent[0].Settings.ContainsKey(ClickHouseEventStore.OldAnalyzerSetting);
        Assert.True(asks ? askedFirst || refused : !askedFirst, $"Asked for the old analyzer: {askedFirst}; expected: {asks}; refused: {refused}.");
        // So too for the settings that spill the candidates' set (#414), which servers before 26.10 refuse: the search
        // runs again without them (and the store's later searches leave them out).
        var spilledSetFirst = sent[0].Settings.ContainsKey(ClickHouseEventStore.ExternalSetSetting);
        var setRefused = await ClickHouseQueryLog.ExternalSetRefusalAsync(data, Ct) is not null;
        Assert.Equal(1 + (askedFirst && refused ? 1 : 0) + (spilledSetFirst && setRefused ? 1 : 0), sent.Count);
        var (id, _) = sent[^1];
        if (report && Backend is ClickHouseBackend)
        {
            await ClickHouseQueryLog.ReportTraceSearchAsync(data, id, filter, Ct);
        }

        var oldAnalyzer = asks && !refused && await ClickHouseQueryLog.VersionAsync(data, Ct) < new Version(26, 10);
        Assert.Equal(oldAnalyzer, await ClickHouseQueryLog.RanOnTheOldAnalyzerAsync(data, id, Ct));
    }

    // a = b = 1 and items [1, 3] in the slow trace; a = 2, b = 0 and items [0] in the fast one.
    private Task<Dataset> TraceLimitDatasetAsync() => Backend.DatasetAsync("trace-limit", TraceLimitSettings,
        new[] { Span(TraceA, "0000000000000001", T0, 400) with { Attributes = Attributes(("http.route", "/orders"), ("a", 1), ("b", 1), ("items", new[] { 1, 3 })) } },
        new[] { Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2) with { Attributes = Attributes(("http.route", "/health"), ("a", 2), ("b", 0), ("items", new[] { 0 })) } });

    private const string TraceDup = "d0000000000000000000000000000001";
    private const string TraceWide = "e0000000000000000000000000000001";

    // S (TraceA): a = b = 1, items [1, 3], m [[{b: [[1]]}]], big 1e308, environment prod, and a failed db client child.
    // F (TraceB): a = 2, b = 0, items [0], m [[{b: [[2]]}]], host b. D: a = 5 and host '', resent later with a = 7 and
    // failed. W: a root before the range (a = 9) and a child in it (a = 8), without a host. The range starts at T0 - 1m.
    private static readonly Span HeavyD = Span(TraceDup, "0000000000000005", T0.AddSeconds(20), 50, name: "GET /d", route: "/d", host: "") with
    {
        Attributes = Attributes(("http.route", "/d"), ("a", 5)),
    };

    private Task<Dataset> TraceHeavyDatasetAsync() => Backend.DatasetAsync("trace-heavy", TraceLimitSettings,
        new[]
        {
            Span(TraceA, "0000000000000001", T0, 400) with
            {
                Environment = "prod",
                Attributes = Attributes(("http.route", "/orders"), ("a", 1), ("b", 1), ("items", new[] { 1, 3 }), ("m", NestedArray(1)), ("big", 1e308)),
            },
            Span(TraceA, "0000000000000002", T0.AddMilliseconds(10), 5, parent: "0000000000000001", name: "SELECT orders", service: "db",
                status: SpanStatuses.Error, kind: SpanKinds.Client) with { Environment = "prod" },
            Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2, name: "GET /health", route: "/health", host: "b") with
            {
                Attributes = Attributes(("http.route", "/health"), ("a", 2), ("b", 0), ("items", new[] { 0 }), ("m", NestedArray(2))),
            },
            HeavyD,
            Span(TraceWide, "0000000000000007", T0.AddMinutes(-10), 1000, name: "GET /w", route: "/w") with
            {
                Attributes = Attributes(("http.route", "/w"), ("a", 9)),
                Resource = new Dictionary<string, string>(),
            },
            Span(TraceWide, "0000000000000008", T0.AddSeconds(30), 20, parent: "0000000000000007", name: "GET /w/child", route: "/w") with
            {
                Attributes = Attributes(("http.route", "/w"), ("a", 8)),
                Resource = new Dictionary<string, string>(),
            },
        },
        new[] { HeavyD with { IngestedAt = T0.AddMinutes(1), Status = SpanStatuses.Error, Attributes = Attributes(("http.route", "/d"), ("a", 7)) } });

    // [[{"b": [[n]]}]]
    private static object NestedArray(int n) => new[] { new[] { new { b = new[] { new[] { n } } } } };

    // The trace-heavy dataset's summaries, whichever span finds them: D's from its first copy, W's from both its spans.
    private static readonly Dictionary<string, TraceSummary> HeavySummaries = new()
    {
        [TraceA] = new(TraceA, T0, 400_000_000, "GET /orders", "api", 2, 1, true),
        [TraceB] = new(TraceB, T0.AddSeconds(5), 2_000_000, "GET /health", "api", 1, 0, true),
        [TraceDup] = new(TraceDup, T0.AddSeconds(20), 50_000_000, "GET /d", "api", 1, 0, true),
        [TraceWide] = new(TraceWide, T0.AddMinutes(-10), 630_020_000_000, "GET /w", "api", 2, 0, true),
    };

    [Fact]
    public async Task Trace_list_sorts_by_duration_and_honors_the_time_range_and_limit()
    {
        var data = Backend.New();
        var ids = Enumerable.Range(0, 3).Select(_ => OtlpTraceTests.NewTraceId()).ToList();
        await Backend.SeedAsync(data,
            new[] { Span(ids[0], "0000000000000001", T0, 10) },
            new[] { Span(ids[1], "0000000000000002", T0.AddMinutes(1), 30), Span(ids[2], "0000000000000003", T0.AddMinutes(2), 20) });

        Assert.Equal([ids[1], ids[2], ids[0]], (await ListTracesAsync(data, "", "&sort=duration")).Traces.Select(t => t.TraceId));
        var range = $"&from={Uri.EscapeDataString(T0.AddSeconds(30).ToString("O"))}&to={Uri.EscapeDataString(T0.AddMinutes(2).ToString("O"))}";
        Assert.Equal([ids[1]], (await ListTracesAsync(data, "", range)).Traces.Select(t => t.TraceId));
        var limited = await ListTracesAsync(data, "", "&limit=2");
        Assert.Equal([ids[2], ids[1]], limited.Traces.Select(t => t.TraceId));
        Assert.True(limited.Truncated);
    }

    [Fact]
    public async Task A_trace_is_summarized_whole_when_only_a_later_span_matches_the_range()
    {
        var data = Backend.New();
        // The root has no service: the summary must not take the child's.
        await Backend.SeedAsync(data,
            new[] { Span(TraceA, "0000000000000001", T0, 3000, name: "root", service: null) },
            new[] { Span(TraceA, "0000000000000002", T0.AddSeconds(2), 500, parent: "0000000000000001", name: "child", service: "db", status: SpanStatuses.Error) });

        var range = $"&from={Uri.EscapeDataString(T0.AddSeconds(1).ToString("O"))}";
        var summary = Assert.Single((await ListTracesAsync(data, "@Status = 'Error'", range)).Traces);

        Assert.Equal(("root", null, 2, 1, true), (summary.RootName, summary.RootService, summary.SpanCount, summary.ErrorCount, summary.HasRoot));
        Assert.Equal((T0, 3_000_000_000L), (summary.Start, summary.DurationNs));
    }

    [Fact]
    public async Task The_trace_list_summarizes_a_resent_span_from_its_first_copy_like_the_waterfall()
    {
        var data = Backend.New();
        var root = Span(TraceA, "0000000000000001", T0, 100);
        var child = Span(TraceA, "0000000000000002", T0.AddMilliseconds(10), 10, parent: root.SpanId, name: "child");
        var later = T0.AddMinutes(1);
        // Resent with other timing, status, parent and service: none of it may show.
        await Backend.SeedAsync(data,
            new[] { root, child },
            new[]
            {
                root with { IngestedAt = later, Start = T0.AddSeconds(-1), ParentSpanId = "00000000000000ff", Service = "other" },
                child with { IngestedAt = later, DurationNs = 5_000_000_000, Status = SpanStatuses.Error },
            });

        await InBothFirstCopyShapesAsync(data, async () =>
        {
            var waterfall = await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct);
            Assert.Equal([(root.Start, root.DurationNs, SpanStatuses.Unset), (child.Start, child.DurationNs, SpanStatuses.Unset)],
                waterfall.Select(s => (s.Start, s.DurationNs, s.Status)));

            var summary = Assert.Single((await ListTracesAsync(data, "")).Traces);
            Assert.Equal(("GET /orders", "api", 2, 0, true), (summary.RootName, summary.RootService, summary.SpanCount, summary.ErrorCount, summary.HasRoot));
            Assert.Equal((T0, 100_000_000L), (summary.Start, summary.DurationNs));

            // Filters and the time range see the first copies too.
            Assert.Empty((await ListTracesAsync(data, "@Status = 'Error'")).Traces);
            Assert.Empty((await ListTracesAsync(data, "@Duration > 1000")).Traces);
            Assert.Empty((await ListTracesAsync(data, "@Service = 'other'")).Traces);
            Assert.Empty((await ListTracesAsync(data, "", $"&to={Uri.EscapeDataString(T0.ToString("O"))}")).Traces);
            Assert.Single((await ListTracesAsync(data, "@Name = 'child'")).Traces);
        });
    }

    /// <summary>
    /// Of a trace's parentless spans that start together (or, without one, of its spans that start first), the root is
    /// the one with the lowest span id, whichever was stored first and whatever its name (#320): on every store, and on
    /// every path of the search: without a filter, with one and, on ClickHouse, with a heavy one (written once, #210).
    /// </summary>
    [Fact]
    public async Task The_root_of_a_trace_among_spans_that_start_together_is_the_lowest_span_id()
    {
        const string tied = "a1000000000000000000000000000001"; // two roots, the higher id stored first
        const string stored = "a1000000000000000000000000000002"; // two roots, the lower id (named last) stored first
        const string orphans = "a1000000000000000000000000000003"; // no root: two orphans start first
        var data = Backend.New(TraceLimitSettings);
        await Backend.SeedAsync(data,
            new[]
            {
                Span(tied, "00000000000000b2", T0, 10, name: "second", service: "b"),
                Span(stored, "00000000000000c1", T0.AddSeconds(1), 10, name: "z first", service: null),
                Span(orphans, "00000000000000d2", T0.AddSeconds(2), 10, parent: "00000000000000ff", name: "orphan two", service: "two"),
            },
            new[]
            {
                Span(tied, "00000000000000b1", T0, 10, name: "first", service: "a"),
                Span(tied, "00000000000000b3", T0.AddMilliseconds(1), 5, parent: "00000000000000b2", name: "child", service: "a"),
                Span(stored, "00000000000000c2", T0.AddSeconds(1), 10, name: "a second", service: "a"),
                Span(orphans, "00000000000000d1", T0.AddSeconds(2), 10, parent: "00000000000000fe", name: "orphan one", service: "one"),
                Span(orphans, "00000000000000d0", T0.AddSeconds(2).AddMilliseconds(1), 10, parent: "00000000000000fe", name: "orphan later"),
            });
        var expected = new Dictionary<string, (string, string?, bool)>
        {
            [tied] = ("first", "a", true),
            [stored] = ("z first", null, true),
            [orphans] = ("orphan one", "one", false),
        };
        const string filter = "@Duration > 1";
        var filters = new List<string> { "", filter };
        if (data.Traces is ClickHouseEventStore)
        {
            var padded = $"({filter}) or (z=y";
            while (!IsHeavyTraceFilter(padded + ")"))
            {
                padded += " or z=y";
            }

            filters.Add(padded + ")");
            Assert.False(IsHeavyTraceFilter(filter));
        }

        await InBothFirstCopyShapesAsync(data, async () =>
        {
            foreach (var search in filters)
            {
                var list = await ListTracesAsync(data, search);
                Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal),
                    list.Traces.Select(t => KeyValuePair.Create(t.TraceId, (t.RootName, t.RootService, t.HasRoot))).OrderBy(e => e.Key, StringComparer.Ordinal));
            }
        });
    }

    /// <summary>
    /// Of a span's copies alike in every column that picks the first copy (ingested together, with the same start,
    /// duration, status, parent, name and service), the waterfall shows the same one on every store, whichever was
    /// stored first (#320): the copies differ in kind, status message, environment, API key, error group, attributes,
    /// events, links or resource. Attributes are compared as stored: "&lt;" is stored escaped (<c>\u003C</c>), so after "=".
    /// </summary>
    [Fact]
    public async Task Of_span_copies_alike_but_for_the_columns_after_the_first_copy_order_the_trace_waterfall_shows_the_same()
    {
        Span At(int i) => Span(TraceA, i.ToString("x16", CultureInfo.InvariantCulture), T0.AddMilliseconds(i), 10, parent: i == 1 ? null : "0000000000000001");
        static Dictionary<string, JsonElement> None() => [];
        var pairs = new (Span Shown, Span Other)[]
        {
            (At(1) with { Kind = SpanKinds.Client }, At(1) with { Kind = SpanKinds.Server }),
            (At(2) with { StatusMessage = "a" }, At(2) with { StatusMessage = null }),
            (At(3) with { StatusMessage = "a" }, At(3) with { StatusMessage = "b" }),
            (At(4) with { Environment = "prod" }, At(4) with { Environment = "test" }),
            (At(5) with { ApiKeyId = 3 }, At(5) with { ApiKeyId = null }),
            (At(6) with { ApiKeyId = 1 }, At(6) with { ApiKeyId = 2 }),
            (At(7) with { ErrorGroup = "a" }, At(7) with { ErrorGroup = "b" }),
            (Span(TraceA, "0000000000000008", T0.AddMilliseconds(8), 10, parent: "0000000000000001", route: "/a"),
                Span(TraceA, "0000000000000008", T0.AddMilliseconds(8), 10, parent: "0000000000000001", route: "/b")),
            (At(9) with { Events = [new SpanEvent("a", T0, None())] }, At(9) with { Events = [new SpanEvent("b", T0, None())] }),
            (At(10) with { Links = [new SpanLink(TraceB, "000000000000000a", None())] }, At(10) with { Links = [new SpanLink(TraceB, "000000000000000b", None())] }),
            (Span(TraceA, "000000000000000b", T0.AddMilliseconds(11), 10, parent: "0000000000000001", host: "a"),
                Span(TraceA, "000000000000000b", T0.AddMilliseconds(11), 10, parent: "0000000000000001", host: "b")),
            (Span(TraceA, "000000000000000c", T0.AddMilliseconds(12), 10, parent: "0000000000000001", route: "="),
                Span(TraceA, "000000000000000c", T0.AddMilliseconds(12), 10, parent: "0000000000000001", route: "<")),
        };
        // Half the shown copies stored first, half last.
        var data = Backend.New();
        await Backend.SeedAsync(data,
            pairs.Select((p, i) => i % 2 == 0 ? p.Shown : p.Other).ToArray(),
            pairs.Select((p, i) => i % 2 == 0 ? p.Other : p.Shown).ToArray());

        var trace = await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct);

        Assert.Equal(pairs.Select(p => (SpanKey(p.Shown), p.Shown.ErrorGroup)), trace.Select(s => (SpanKey(s), s.ErrorGroup)));
    }

    [Fact]
    public async Task A_trace_of_thousands_of_spans_is_the_same_when_its_waterfall_spills()
    {
        // One trace of 3,000 spans, every tenth sent again later with another start, duration and status: the waterfall
        // shows the first copies, in order, also when its sort spills to disk.
        var spans = Enumerable.Range(1, 3000).Select(i => Span(TraceA, i.ToString("x16", CultureInfo.InvariantCulture), T0.AddMilliseconds(i), 10,
            parent: i == 1 ? null : "0000000000000001", name: $"step {i}")).ToArray();
        var resent = spans.Where((_, k) => k % 10 == 9)
            .Select(s => s with { IngestedAt = T0.AddMinutes(1), Start = s.Start.AddSeconds(-10), DurationNs = 5_000_000_000, Status = SpanStatuses.Error })
            .ToArray();
        var data = Backend.New();
        await Backend.SeedAsync(data, spans, resent);

        var trace = await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct);
        Assert.Equal(spans.Select(SpanKey), trace.Select(SpanKey));

        // ClickHouse: the same spans when the sort that keeps the first copies spills to disk (its limit divided across the
        // query's streams, so 64 KiB rather than 1 byte; 3,300 rows of every column, some 600 KiB, pass it).
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            const long sortSpillBytes = 64 * 1024;
            var spillBytes = clickHouse.TraceSpillBytes;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.TraceSpillBytes = sortSpillBytes;
            try
            {
                Assert.Equal(trace.Select(SpanKey), (await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct)).Select(SpanKey));
            }
            finally
            {
                clickHouse.TraceSpillBytes = spillBytes;
            }

            // The rerun wrote sort parts to disk, at its limit whatever the server's memory.
            var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, sortSpillBytes, expected: 1, Ct));
            Assert.True(spill.SortParts > 0 && spill.SortBytes == sortSpillBytes && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString());
            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} trace waterfall, sort spilling", spill.ToString());
        }
    }

    [Fact]
    public async Task The_trace_list_of_thousands_of_traces_is_the_same_when_it_spills()
    {
        // 3,000 traces of three spans (one in three failing below its root), every tenth with its root and child sent again
        // later with another start, parent, service, name, duration and status: the first copies count, also when the
        // search spills to disk.
        const int traces = 3000;
        var first = new List<Span>();
        var resent = new List<Span>();
        for (var i = 1; i <= traces; i++)
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            var start = T0.AddMilliseconds(i);
            var root = Span(trace, "0000000000000001", start, 100 + (i % 50));
            var child = Span(trace, "0000000000000002", start.AddMilliseconds(1), 10, parent: root.SpanId, name: "SELECT orders",
                service: "db", kind: SpanKinds.Client, status: i % 3 == 0 ? SpanStatuses.Error : SpanStatuses.Unset);
            first.AddRange([root, child, Span(trace, "0000000000000003", start.AddMilliseconds(2), 5, parent: child.SpanId, name: "parse", service: "db")]);
            if (i % 10 == 0)
            {
                resent.Add(root with { IngestedAt = T0.AddMinutes(1), Start = start.AddSeconds(-10), ParentSpanId = "00000000000000ff", Service = "other", Name = "resent" });
                resent.Add(child with { IngestedAt = T0.AddMinutes(1), DurationNs = 5_000_000_000, Status = SpanStatuses.Error });
            }
        }

        var data = Backend.New();
        await Backend.SeedAsync(data, first.ToArray(), resent.ToArray());
        string Summary(int i) => string.Create(CultureInfo.InvariantCulture,
            $"{i:x32} {T0.AddMilliseconds(i):O} {(100 + (i % 50)) * 1_000_000L} GET /orders api 3/{(i % 3 == 0 ? 1 : 0)} root");
        var searches = new (string Filter, string Extra)[]
        {
            ("", "&limit=1000"),
            ("@Status = 'Error'", "&sort=duration&limit=1000"),
            ("@Name = 'parse' and @Service = 'db'", $"&from={Uri.EscapeDataString(T0.AddMilliseconds(500).ToString("O"))}&to={Uri.EscapeDataString(T0.AddMilliseconds(1500).ToString("O"))}"),
        };
        var lists = new List<TraceEndpoints.TraceListDto>();
        foreach (var (filter, extra) in searches)
        {
            lists.Add(await ListTracesAsync(data, filter, extra));
        }

        static string Summarized(TraceSummary t) => string.Create(CultureInfo.InvariantCulture,
            $"{t.TraceId} {t.Start:O} {t.DurationNs} {t.RootName} {t.RootService} {t.SpanCount}/{t.ErrorCount} {(t.HasRoot ? "root" : "no root")}");
        // Newest first, the first 1,000.
        Assert.Equal(Enumerable.Range(1, traces).Reverse().Take(1000).Select(Summary), lists[0].Traces.Select(Summarized));
        Assert.True(lists[0].Truncated);
        // Failed (one in three, none by a resent copy), longest first: all 1,000.
        Assert.Equal(
            Enumerable.Range(1, traces).Where(i => i % 3 == 0).OrderByDescending(i => i % 50).ThenBy(i => i).Select(Summary),
            lists[1].Traces.Select(Summarized));
        // Whose leaf starts in the range: [T0 + 500 ms, T0 + 1500 ms) less its 2 ms after the trace.
        Assert.Equal(Enumerable.Range(498, 1000).Reverse().Take(TraceSearch.DefaultLimit).Select(Summary), lists[2].Traces.Select(Summarized));

        // ClickHouse: the same lists when the search's first-copy sort and its aggregation by trace spill to disk, with its
        // first copies taken either way (#321). The
        // sort's limit is divided across the query's streams (one per thread), so at 64 KiB each stream still has a limit
        // (1 byte would be 0, which is off), and every search's candidate spans (9,600 rows without a filter, 4,200 for the
        // failed traces and 3,200 in the range, of a dozen columns: some 300 KiB at least) pass it in every stream that
        // has them. The aggregation is made two-level from its first key (ForceTwoLevelAggregation), which overrides its
        // key batches; the store's own aggregation settings run in the reruns without it below.
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            // One query per search, over the whole range (the windows from now, #349, hold none of these traces), and the
            // candidates' set not capped at the sort's few KiB (3,000 trace ids take more).
            const long sortSpillBytes = 64 * 1024;
            var spillBytes = clickHouse.TraceSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var (windows, setBytes) = (clickHouse.TraceSearchWindows, clickHouse.CandidateSetBytes);
            (clickHouse.TraceSearchWindows, clickHouse.CandidateSetBytes) = (false, 0);
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.TraceSpillBytes = sortSpillBytes;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                await InBothFirstCopyShapesAsync(data, async () =>
                {
                    for (var s = 0; s < searches.Length; s++)
                    {
                        Assert.Equal(JsonSerializer.Serialize(lists[s]), JsonSerializer.Serialize(await ListTracesAsync(data, searches[s].Filter, searches[s].Extra)));
                    }
                }, aggregations: false);
            }
            finally
            {
                clickHouse.TraceSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            // The reruns spilled (they compare results only, so they would pass with nothing spilled): each query wrote
            // sort and aggregation parts to disk, though it used nowhere near the server's memory: it set the sort's limit
            // and turned off the wait for a ratio of the server's memory (max_bytes_ratio_before_external_sort; a server
            // without that setting, before ClickHouse 24.12, spills at the limit alone).
            var spills = await ClickHouseQueryLog.SpillsAsync(data, spilling, sortSpillBytes, expected: 2 * searches.Length, Ct);
            Assert.Equal(2 * searches.Length, spills.Count);
            Assert.All(spills, spill => Assert.True(
                spill.SortParts > 0 && spill.AggregationParts > 0 && spill.SortBytes == sortSpillBytes && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString()));
            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} trace search, sort spilling", string.Join("; ", spills));

            // And with the store's own aggregation settings: key batches until the query has grown to twice its limit
            // (128 KiB here, which these searches pass), then by the server's defaults. On a server whose aggregations
            // don't measure their own size (before 26.9), the batches' byte threshold has the aggregation spill, few as
            // its keys are: at 0 (council r1), it never became two-level below 10,000 keys, so never spilled.
            var byKeys = clickHouse.SpillAggregationsByKeys;
            clickHouse.TraceSpillBytes = sortSpillBytes;
            try
            {
                foreach (var batches in (bool[])[true, false])
                {
                    clickHouse.SpillAggregationsByKeys = batches;
                    var since = await ClickHouseQueryLog.NowAsync(data, Ct);
                    for (var s = 0; s < searches.Length; s++)
                    {
                        Assert.Equal(JsonSerializer.Serialize(lists[s]), JsonSerializer.Serialize(await ListTracesAsync(data, searches[s].Filter, searches[s].Extra)));
                    }

                    // Every search logged (council r2: none would pass Assert.All), with the batches' settings or without.
                    var run = await ClickHouseQueryLog.SpillsAsync(data, since, sortSpillBytes, expected: searches.Length, Ct);
                    ClickHouseQueryLog.Note(
                        $"{ClickHouseQueryLog.Backend(data)} trace search, sort spilling, aggregations {(batches ? "in key batches" : "by the server's defaults")}",
                        string.Join("; ", run));
                    Assert.Equal(searches.Length, run.Count);
                    Assert.All(run, spill => Assert.Equal(
                        batches ? ((long)ClickHouseEventStore.AggregationSpillKeys, 2 * sortSpillBytes) : (0L, 0L),
                        (spill.AggregationKeys, spill.AggregationKeyBytes)));
                    if (batches && byKeys)
                    {
                        Assert.All(run, spill => Assert.True(spill.AggregationParts > 0, spill.ToString()));
                    }
                }
            }
            finally
            {
                clickHouse.TraceSpillBytes = spillBytes;
                clickHouse.SpillAggregationsByKeys = byKeys;
                (clickHouse.TraceSearchWindows, clickHouse.CandidateSetBytes) = (windows, setBytes);
            }

            // And with the candidates' set spilled to disk from its first byte (#414): the same lists. From ClickHouse
            // 26.10 each search's query writes its set (max_bytes_before_external_set); a server before rejects the
            // setting, and the search runs again without it, as the spill settings' fallback has it.
            var external = clickHouse.ExternalSetBytes;
            (clickHouse.TraceSearchWindows, clickHouse.CandidateSetBytes, clickHouse.ExternalSetBytes) = (false, 0, 1);
            try
            {
                var since = await ClickHouseQueryLog.NowAsync(data, Ct);
                for (var s = 0; s < searches.Length; s++)
                {
                    Assert.Equal(JsonSerializer.Serialize(lists[s]), JsonSerializer.Serialize(await ListTracesAsync(data, searches[s].Filter, searches[s].Extra)));
                }

                var spillsSets = await ClickHouseQueryLog.VersionAsync(data, Ct) >= new Version(26, 10);
                var setParts = await ClickHouseQueryLog.SetSpillsAsync(data, since, 1, expected: spillsSets ? searches.Length : 0, Ct);
                ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} trace search, candidates' set spilling", $"{string.Join(", ", setParts)} set parts");
                Assert.Equal(spillsSets ? searches.Length : 0, setParts.Count);
                Assert.All(setParts, parts => Assert.True(parts > 0));
            }
            finally
            {
                (clickHouse.TraceSearchWindows, clickHouse.CandidateSetBytes, clickHouse.ExternalSetBytes) = (windows, setBytes, external);
            }
        }
    }

    /// <summary>
    /// Newest first, a ClickHouse trace search reads its candidates from the last 15 minutes of the range, then 2 hours,
    /// then a day, then the whole range, until the page fills and its last trace starts in the window (#349): each page
    /// is the whole range's read at once, over traces dense near the end, sparse over days, starting before a window
    /// with a span in it, resent with a copy in a window but the first before it (and the other way round), found by a
    /// heavy filter and within a scope; also with no end (now) and a start within the windows.
    /// </summary>
    [Fact]
    public async Task Newest_first_trace_pages_are_the_same_read_by_windows_as_over_the_whole_range()
    {
        var data = Backend.New(TraceLimitSettings);
        Assert.SkipUnless(data.Traces is ClickHouseEventStore, "Candidate windows are ClickHouse's.");
        var clickHouse = (ClickHouseEventStore)data.Traces;
        string Id(char kind, int i) => kind + i.ToString("x31", CultureInfo.InvariantCulture);
        Span[] Trace(string id, DateTimeOffset start, string status = SpanStatuses.Unset) =>
        [
            Span(id, "0000000000000001", start, 50),
            Span(id, "0000000000000002", start.AddMilliseconds(1), 10, parent: "0000000000000001", name: "SELECT", service: "db", status: status),
        ];
        var first = new List<Span>();
        var resent = new List<Span>();
        // Dense: 40 traces in the last 10 minutes, one in four failing.
        for (var i = 0; i < 40; i++)
        {
            first.AddRange(Trace(Id('d', i), T0.AddMinutes(-10).AddSeconds(10 * i), i % 4 == 0 ? SpanStatuses.Error : SpanStatuses.Unset));
        }

        // Straddling: a root 20 to 24 minutes back, a child in the last 15 (failing).
        for (var i = 0; i < 5; i++)
        {
            first.Add(Span(Id('5', i), "0000000000000001", T0.AddMinutes(-20 - i), 1000));
            first.Add(Span(Id('5', i), "0000000000000002", T0.AddMinutes(-5).AddSeconds(i), 10, parent: "0000000000000001", status: SpanStatuses.Error));
        }

        // Resent: the first copy an hour back, the later one a minute back (failing); and the first copy 2 minutes back,
        // the later 3 hours back (failing).
        for (var i = 0; i < 5; i++)
        {
            var root = Span(Id('c', i), "0000000000000001", T0.AddHours(-1).AddMinutes(-i), 100);
            first.Add(root);
            resent.Add(root with { IngestedAt = T0.AddMinutes(1), Start = T0.AddMinutes(-1), Status = SpanStatuses.Error });
        }

        for (var i = 0; i < 2; i++)
        {
            var root = Span(Id('e', i), "0000000000000001", T0.AddMinutes(-2).AddSeconds(-i), 100);
            first.Add(root);
            resent.Add(root with { IngestedAt = T0.AddMinutes(1), Start = T0.AddHours(-3), Status = SpanStatuses.Error });
        }

        // Sparse: one an hour from 3 to 32 hours back, one in three failing; and one a minute after the end.
        for (var i = 0; i < 30; i++)
        {
            first.AddRange(Trace(Id('a', i), T0.AddHours(-3 - i), i % 3 == 0 ? SpanStatuses.Error : SpanStatuses.Unset));
        }

        first.AddRange(Trace(Id('f', 0), T0.AddMinutes(1)));
        await Backend.SeedAsync(data, first.ToArray(), resent.ToArray());

        const string errors = "@Status = 'Error'";
        var heavy = $"({errors}) or (z=y";
        while (!IsHeavyTraceFilter(heavy + ")"))
        {
            heavy += " or z=y";
        }

        heavy += ")";
        Predicate Parse(string filter) => TqlParser.Parse(filter, TqlTarget.Spans);
        // Heavy searches read the range alone (each window would analyse the filter again), in one query or, where the
        // server refuses the old analyzer, two: not counted here (ClickHouseSpillSettingsTests counts them).
        var searches = new (string Name, TraceSearch Search, int? Queries)[]
        {
            ("dense", new() { Limit = 10, To = T0 }, 1),
            ("a straddling trace last in the narrowest window", new() { Limit = 45, To = T0 }, 2),
            ("every window, then the range", new() { Limit = 100, To = T0 }, 4),
            ("failing", new() { Limit = 5, To = T0, Filter = Parse(errors) }, 1),
            ("failing, past the dense", new() { Limit = 20, To = T0, Filter = Parse(errors) }, 3),
            ("failing, heavy", new() { Limit = 5, To = T0, Filter = Parse(heavy) }, null),
            ("failing, heavy, past the dense", new() { Limit = 20, To = T0, Filter = Parse(heavy) }, null),
            ("within half an hour", new() { Limit = 100, From = T0.AddMinutes(-30), To = T0 }, 2),
            ("starting after straddling roots", new() { Limit = 50, From = T0.AddMinutes(-22), To = T0 }, 2),
            ("no end", new() { Limit = 10 }, 1),
            ("an end an hour ahead of now", new() { Limit = 10, To = T0.AddHours(1) }, 1),
            ("in scope", new() { Limit = 45, To = T0, Scope = Parse("@Service = 'api'") }, 2),
            ("longest first", new() { Limit = 10, To = T0, Sort = TraceSort.Duration }, 1),
        };

        var windows = clickHouse.TraceSearchWindows;
        try
        {
            foreach (var (name, search, queries) in searches)
            {
                var at = search with { Now = T0 };
                clickHouse.TraceSearchWindows = false;
                var whole = await data.Traces.ListTracesAsync(at, Ct);
                clickHouse.TraceSearchWindows = true;
                var sent = 0;
                clickHouse.TraceSearchSent = (_, _) => Interlocked.Increment(ref sent);
                var windowed = await data.Traces.ListTracesAsync(at, Ct);
                clickHouse.TraceSearchSent = null;

                Assert.True(whole.Count > 0, name);
                Assert.Equal(JsonSerializer.Serialize(whole), JsonSerializer.Serialize(windowed));
                if (queries is { } expected)
                {
                    Assert.True(expected == sent, $"{name}: {sent} queries, expected {expected}");
                }
            }

            // The resent traces' later copies make them candidates, but their first copies decide: a failing first copy
            // matches, a failing later one doesn't.
            var failing = await data.Traces.ListTracesAsync(new TraceSearch { Limit = 100, To = T0, Now = T0, Filter = Parse(errors) }, Ct);
            Assert.DoesNotContain(failing, t => t.TraceId[0] is 'c' or 'e');
            Assert.Equal(10 + 5 + 10, failing.Count);
        }
        finally
        {
            clickHouse.TraceSearchWindows = windows;
            clickHouse.TraceSearchSent = null;
        }
    }

    [Fact]
    public async Task Trace_durations_do_not_overflow_when_spans_end_after_2262()
    {
        // Ingest accepts starts up to 2149-06-06 and durations up to 2^63 - 1 ns, so a span may end after 2262, where
        // Unix nanoseconds overflow 64 bits.
        var data = Backend.New();
        var start = DateTimeOffset.Parse("2149-06-06T23:59:00Z");
        await Backend.SeedAsync(data, new[]
        {
            Span(TraceA, "0000000000000001", T0, 1000),
            Span(TraceA, "0000000000000002", T0.AddSeconds(10), 10_000, parent: "0000000000000001"),
            Span(TraceB, "0000000000000003", start, 1) with { DurationNs = long.MaxValue },
            Span(TraceB, "0000000000000004", start.AddSeconds(30), 1, parent: "0000000000000003") with { DurationNs = long.MaxValue },
        });

        var list = await ListTracesAsync(data, "", "&sort=duration");

        Assert.Equal([(TraceB, start, long.MaxValue), (TraceA, T0, 20_000_000_000L)], list.Traces.Select(t => (t.TraceId, t.Start, t.DurationNs)));
    }

    [Theory]
    [InlineData("@Level = 'Error'", "firing", 3.0)]
    [InlineData("select avg(Elapsed) where @Service = 'api'", "firing", 150.0)]
    [InlineData("select max(Elapsed) where @Service = 'web'", "ok", null)]
    public async Task Alert_rules_evaluate_on_the_stored_events(string query, string status, double? value)
    {
        var data = Backend.New(new Dictionary<string, string> { ["Alerts:Enabled"] = "false" });
        await Backend.SeedAsync(data,
            $$"""[{ "timestamp": "{{T0.AddMinutes(-30):O}}", "level": "Error", "message": "old", "service": "api", "Elapsed": 900 }]""",
            $$"""
            [
              { "timestamp": "{{T0.AddSeconds(-50):O}}", "level": "Error", "message": "a", "service": "api", "Elapsed": 100 },
              { "timestamp": "{{T0.AddSeconds(-40):O}}", "level": "Error", "message": "b", "service": "api", "Elapsed": 200 },
              { "timestamp": "{{T0.AddSeconds(-30):O}}", "level": "Error", "message": "c", "service": "web" },
              { "timestamp": "{{T0.AddSeconds(-20):O}}", "message": "d", "service": "web" }
            ]
            """);
        var created = await data.Client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Rule", query, @operator = ">", threshold = 2, window = "1m", interval = "10s", suppressFor = "5m", muted = false, channelIds = Array.Empty<int>() },
            Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        await data.Server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0, Ct);

        var state = (await data.Client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.Equal(status, state.GetProperty("status").GetString());
        var last = state.GetProperty("lastValue");
        Assert.Equal(value, last.ValueKind == JsonValueKind.Null ? null : last.GetDouble());
    }

    /// <summary>
    /// Runs <paramref name="check"/>, then on ClickHouse again with the store's first copies taken the other way (#321):
    /// LIMIT 1 BY where the server's LIMIT BY doesn't stream over sorted input (before 26.8), or the window where it does,
    /// and with <paramref name="aggregations"/> its aggregations spilling the other way (key batches or not). Both give the
    /// same on every release, whichever the server picks.
    /// </summary>
    private static async Task InBothFirstCopyShapesAsync(Dataset data, Func<Task> check, bool aggregations = true)
    {
        await check();
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            var (limitByInOrder, byKeys) = (clickHouse.LimitByInOrder, clickHouse.SpillAggregationsByKeys);
            (clickHouse.LimitByInOrder, clickHouse.SpillAggregationsByKeys) = (!limitByInOrder, aggregations ? !byKeys : byKeys);
            try
            {
                await check();
            }
            finally
            {
                (clickHouse.LimitByInOrder, clickHouse.SpillAggregationsByKeys) = (limitByInOrder, byKeys);
            }
        }
    }

    private static async Task<TraceEndpoints.TraceListDto> ListTracesAsync(Dataset data, string filter, string extra = "")
    {
        var response = await data.Client.GetAsync($"/api/traces?filter={Uri.EscapeDataString(filter)}{extra}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TraceEndpoints.TraceListDto>(Ct))!;
    }

    private static Span Span(
        string traceId, string spanId, DateTimeOffset start, int durationMs, string? parent = null, string name = "GET /orders",
        string? service = "api", string status = SpanStatuses.Unset, string kind = SpanKinds.Server, string route = "/orders",
        string host = "a") => new()
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = parent,
            Name = name,
            Kind = kind,
            Start = start,
            DurationNs = durationMs * 1_000_000L,
            Status = status,
            IngestedAt = T0,
            Service = service,
            Attributes = new Dictionary<string, JsonElement> { ["http.route"] = JsonSerializer.SerializeToElement(route) },
            Resource = new Dictionary<string, string> { ["host"] = host },
        };

    private static string SpanKey(Span s) => string.Join('|',
        s.TraceId, s.SpanId, s.ParentSpanId, s.Name, s.Kind, s.Start.UtcTicks, s.DurationNs, s.Status, s.StatusMessage,
        s.IngestedAt.UtcTicks, s.Service, s.Environment, JsonSerializer.Serialize(s.Attributes),
        JsonSerializer.Serialize(s.Events), JsonSerializer.Serialize(s.Links),
        string.Join(',', s.Resource.Select(kv => $"{kv.Key}={kv.Value}")), s.ApiKeyId);
}
