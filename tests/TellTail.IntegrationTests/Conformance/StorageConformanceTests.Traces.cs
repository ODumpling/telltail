using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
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
    public async Task Trace_filters_at_the_length_limit_run_on_the_store(string filter, string expected)
    {
        // The issue's shapes (#197), filled up to the length limit, and the heaviest ones (#210): a=b, which reads both
        // attributes as every type, modulo chains, the most syntax tree per character, and nested array matches. On
        // ClickHouse they run on the old analyzer, whose analysis of them was five to ten times faster, and the test
        // output (and a GitHub Actions job summary) reports the time each took on the server.
        Assert.True(filter.Length <= TqlParser.MaxLength);
        var data = await TraceLimitDatasetAsync();
        var ids = new Dictionary<string, string> { ["slow"] = TraceA, ["fast"] = TraceB };

        var onClickHouse = Backend is ClickHouseBackend or MigratedBackend;
        var since = onClickHouse ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
        var list = await ListTracesAsync(data, filter);
        if (Backend is ClickHouseBackend)
        {
            await ClickHouseQueryLog.ReportTracesAsync(data, since, filter, Ct);
        }

        if (onClickHouse)
        {
            Assert.Equal([true], await ClickHouseQueryLog.TraceSearchesOnTheOldAnalyzerAsync(data, since, Ct));
        }

        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(k => ids[k]).Order(), list.Traces.Select(t => t.TraceId).Order());
    }

    public static TheoryData<string, string> TraceFiltersAtTheLimit() => new()
    {
        { UpToTheLimit(i => $"a{i} = {i}"), "" },
        { UpToTheLimit(i => $"a{i} in [0, 1, null]"), "fast,slow" }, // null matches the missing attributes
        { UpToTheLimit(_ => "`http.route`=@Name"), "" },
        { UpToTheLimit(_ => "`http.route`!=@Name"), "fast,slow" },
        { UpToTheLimit(_ => "a=b"), "slow" },
        { ModuloChains, "fast" }, // every a % a % ... is 0
        { UpToTheLimit(_ => "a[*][?].b[*][?]=1"), "" }, // a is no array
    };

    /// <summary>
    /// A trace filter whose SQL is large runs on ClickHouse's old analyzer (#210): each filter here, alone and padded with
    /// terms that match nothing past <see cref="ClickHouseEventStore.OldAnalyzerFilterSql"/> characters of SQL, finds the
    /// same traces (on ClickHouse, the padded one on the old analyzer, the one alone on the new). Values as each type, in
    /// arithmetic, as null, exactly, in arrays (lambdas, which the old analyzer binds wrongly when nested under one name),
    /// patterns and extracts (bound once by a lambda).
    /// </summary>
    [Theory]
    [InlineData("a = b or b = a", "slow")]
    [InlineData("a = 1 or a = 2", "fast,slow")]
    [InlineData("a = 2 or a = 'x' or a = true", "fast")]
    [InlineData("@Duration < 100 and (a = 2 or a = 3)", "fast")]
    [InlineData("a % a = 0 and a % 2 = 0", "fast")]
    [InlineData("typeof(a) = 'number' and a > 1 and a < 3", "fast")]
    [InlineData("a = 9007199254740993 or a = 1", "slow")]
    [InlineData("has(b) and b = 0 and b != a", "fast")]
    [InlineData("items[?] = a or a = 5", "slow")]
    [InlineData("items[*] = b and b != null", "fast")]
    [InlineData("items[*] > 0 and items[?] > 2", "slow")]
    [InlineData("c = null and c in [1, null]", "fast,slow")]
    [InlineData("not (a = 1 or a = 2)", "")]
    [InlineData("`http.route` like '/ord%' or `http.route` ci_contains 'HEALTH'", "fast,slow")]
    [InlineData("extract(`http.route`, '/([a-z]+)') = 'health'", "fast")]
    public async Task Trace_filters_with_large_sql_match_as_they_do_alone(string filter, string expected)
    {
        var data = await TraceLimitDatasetAsync();
        var ids = new Dictionary<string, string> { ["slow"] = TraceA, ["fast"] = TraceB };
        var traces = expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(k => ids[k]).Order().ToList();
        var padded = $"({filter}) or (z0 = 'x'";
        for (var i = 1; SqlTranslator.Translate(TqlParser.Parse(padded + ")", TqlTarget.Spans), ClickHouseDialect.Instance, target: TqlTarget.Spans).Sql.Length < ClickHouseEventStore.OldAnalyzerFilterSql; i++)
        {
            padded += $" or z{i} = 'x'";
        }

        padded += ")";
        Assert.True(padded.Length <= TqlParser.MaxLength);
        var onClickHouse = Backend is ClickHouseBackend or MigratedBackend;

        foreach (var (text, oldAnalyzer) in new[] { (filter, false), (padded, true) })
        {
            var since = onClickHouse ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
            var list = await ListTracesAsync(data, text);
            Assert.Equal(traces, list.Traces.Select(t => t.TraceId).Order());
            if (onClickHouse)
            {
                Assert.Equal([oldAnalyzer], await ClickHouseQueryLog.TraceSearchesOnTheOldAnalyzerAsync(data, since, Ct));
            }
        }
    }

    // a = b = 1 and items [1, 3] in the slow trace; a = 2, b = 0 and items [0] in the fast one.
    private Task<Dataset> TraceLimitDatasetAsync() => Backend.DatasetAsync("trace-limit",
        new[] { Span(TraceA, "0000000000000001", T0, 400) with { Attributes = Attributes(("http.route", "/orders"), ("a", 1), ("b", 1), ("items", new[] { 1, 3 })) } },
        new[] { Span(TraceB, "0000000000000003", T0.AddSeconds(5), 2) with { Attributes = Attributes(("http.route", "/health"), ("a", 2), ("b", 0), ("items", new[] { 0 })) } });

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

        // ClickHouse: the same lists when the search's first-copy sort and its aggregation by trace spill to disk. The
        // sort's limit is divided across the query's streams (one per thread), so at 64 KiB each stream still has a limit
        // (1 byte would be 0, which is off), and every search's candidate spans (9,600 rows without a filter, 4,200 for the
        // failed traces and 3,200 in the range, of a dozen columns: some 300 KiB at least) pass it in every stream that
        // has them.
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            const long sortSpillBytes = 64 * 1024;
            var spillBytes = clickHouse.TraceSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.TraceSpillBytes = sortSpillBytes;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                for (var s = 0; s < searches.Length; s++)
                {
                    Assert.Equal(JsonSerializer.Serialize(lists[s]), JsonSerializer.Serialize(await ListTracesAsync(data, searches[s].Filter, searches[s].Extra)));
                }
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
            var spills = await ClickHouseQueryLog.SpillsAsync(data, spilling, sortSpillBytes, expected: searches.Length, Ct);
            Assert.Equal(searches.Length, spills.Count);
            Assert.All(spills, spill => Assert.True(
                spill.SortParts > 0 && spill.AggregationParts > 0 && spill.SortBytes == sortSpillBytes && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString()));
            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} trace search, sort spilling", string.Join("; ", spills));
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
