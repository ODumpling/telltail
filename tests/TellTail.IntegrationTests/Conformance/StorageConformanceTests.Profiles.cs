using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Server;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>Profiles: ingest, the profile types, flame graphs (merging, filters, overlap, truncation), series and retention.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly DateTimeOffset Pr0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
    private const string P0Trace = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string P0Span = "00f067aa0ba902b7";
    private const string P0OtherSpan = "1111111111111111";

    [Fact]
    public async Task Profile_types_are_listed_per_service_with_profiles_and_totals()
    {
        var data = await ProfilesAsync();

        var response = await data.Client.GetFromJsonAsync<JsonElement>($"/api/profiles/types?from={Q(Pr0.AddHours(-1))}&to={Q(Pr0.AddHours(1))}", Ct);

        Assert.False(response.GetProperty("truncated").GetBoolean());
        Assert.Equal(
            [
                "billing cpu nanoseconds 1 50 2026-12-03T12:01:00",
                "checkout alloc_space bytes 1 1000 2026-12-03T12:00:00",
                "checkout cpu nanoseconds 3 127 2026-12-03T12:01:50",
                "checkout wall nanoseconds 1 99 2026-12-03T12:02:00",
            ],
            response.GetProperty("types").EnumerateArray().Select(t =>
                $"{t.GetProperty("service").GetString()} {t.GetProperty("type").GetString()} {t.GetProperty("unit").GetString()} " +
                $"{t.GetProperty("profiles").GetInt64()} {t.GetProperty("total").GetInt64()} {t.GetProperty("lastSeen").GetDateTimeOffset().UtcDateTime:yyyy-MM-ddTHH:mm:ss}"));
        Assert.Empty((await data.Profiles.ListProfileTypesAsync(new ProfileTypeQuery { From = Pr0.AddHours(1) }, Ct)));
        Assert.Equal(2, (await data.Profiles.ListProfileTypesAsync(new ProfileTypeQuery { Limit = 2 }, Ct)).Count);
    }

    [Fact]
    public async Task Profile_types_count_up_to_4000_profiles_exactly()
    {
        // Past that ClickHouse counts them approximately (uniqCombined64), in memory that doesn't grow with them (#330).
        const int profiles = 4000;
        var data = Backend.New();
        await Backend.SeedAsync(data, Enumerable.Range(0, profiles).Select(n => Sample($"p{n}", Pr0, 1, "main")).ToArray());

        var types = await data.Profiles.ListProfileTypesAsync(new ProfileTypeQuery { From = Pr0.AddHours(-1), To = Pr0.AddHours(1) }, Ct);

        Assert.Equal((profiles, profiles), (Assert.Single(types).Profiles, Assert.Single(types).Total));
    }

    public static TheoryData<string, string> FlameGraphs => new()
    {
        // Every checkout cpu stack in the range, merged across profiles, segments and trace links.
        { "service=checkout", "total 127/0; -main 127/0; --gc 10/10; --handle 102/0; ---parse 65/65; ---render 37/37; --idle 15/15" },
        // Every service.
        { "", "total 177/0; -main 177/0; --charge 50/50; --gc 10/10; --handle 102/0; ---parse 65/65; ---render 37/37; --idle 15/15" },
        // A trace, then one of its spans.
        { $"service=checkout&traceId={P0Trace}", "total 45/0; -main 45/0; --handle 45/0; ---parse 45/45" },
        { $"service=checkout&spanId={P0Span.ToUpperInvariant()}", "total 40/0; -main 40/0; --handle 40/0; ---parse 40/40" },
        // Another sample type of the same service.
        { "service=checkout&type=alloc_space:bytes", "total 1000/0; -main 1000/0; --handle 1000/0; ---alloc 1000/1000" },
        // Nothing matches.
        { "service=nobody", "total 0/0" },
    };

    [Theory]
    [MemberData(nameof(FlameGraphs))]
    public async Task Flame_graphs_merge_stacks_across_profiles_and_filter(string filter, string expected)
    {
        var data = await ProfilesAsync();
        var type = filter.Contains("type=", StringComparison.Ordinal) ? "" : "type=cpu:nanoseconds&";

        var graph = await FlameGraphAsync(data, $"{type}{filter}&from={Q(Pr0.AddHours(-1))}&to={Q(Pr0.AddHours(1))}");

        Assert.Equal(expected, Render(graph));
        Assert.False(graph.GetProperty("truncated").GetBoolean());
    }

    [Theory]
    // Profile a (12:00:00 to 12:00:10) overlaps 12:00:05; e (12:01:50 to 12:02:10) overlaps 12:02:00, and c (12:01:00 to 12:01:10) doesn't.
    [InlineData(5, 6, "total 100/0; -main 100/0; --gc 10/10; --handle 90/0; ---parse 60/60; ---render 30/30")]
    [InlineData(120, 125, "total 7/0; -main 7/0; --handle 7/0; ---render 7/7")]
    [InlineData(75, 105, "total 0/0")]
    public async Task A_flame_graph_reads_the_profiles_overlapping_its_range(int from, int to, string expected)
    {
        var data = await ProfilesAsync();

        var graph = await FlameGraphAsync(data, $"type=cpu:nanoseconds&service=checkout&from={Q(Pr0.AddSeconds(from))}&to={Q(Pr0.AddSeconds(to))}");

        Assert.Equal(expected, Render(graph));
    }

    [Fact]
    public async Task Stacks_past_the_limit_are_left_out_of_the_flame_graph_but_counted_in_its_total()
    {
        var data = await ProfilesAsync();
        var filter = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", Service = "checkout", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };

        var stacks = await data.Profiles.ReadStacksAsync(filter, maxStacks: 2, FlameGraph.MaxStackSize, Ct);

        Assert.Equal((127L, 4L), (stacks.Total, stacks.StackCount));
        Assert.Equal(["main;handle;parse 65", "main;handle;render 37"], stacks.Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}"));
        var graph = FlameGraph.Build(stacks, cancellationToken: Ct);
        Assert.True(graph.Truncated);
        Assert.Equal((127L, 25L), (graph.Nodes[0].Total, graph.Nodes[0].Self));
    }

    [Theory]
    // The largest stacks first, each its names' bytes plus 32 a frame: parse 111, render 112, idle 72, gc 70 (295 with
    // idle). Reading stops before the stack that would pass the size limit; gc, which would still fit, isn't read either.
    [InlineData(223, new[] { "main;handle;parse 65", "main;handle;render 37" })]
    [InlineData(294, new[] { "main;handle;parse 65", "main;handle;render 37" })]
    [InlineData(295, new[] { "main;handle;parse 65", "main;handle;render 37", "main;idle 15" })]
    [InlineData(110, new string[0])]
    [InlineData(0, new string[0])]
    public async Task Stacks_past_the_size_limit_are_left_out_of_the_flame_graph_but_counted_in_its_total(long maxSize, string[] expected)
    {
        var data = await ProfilesAsync();
        var filter = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", Service = "checkout", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };

        var stacks = await data.Profiles.ReadStacksAsync(filter, maxStacks: 10, maxSize, Ct);

        Assert.Equal((127L, 4L), (stacks.Total, stacks.StackCount));
        Assert.Equal(expected, stacks.Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}"));
        var graph = FlameGraph.Build(stacks, cancellationToken: Ct);
        Assert.True(graph.Truncated);
        Assert.Equal(127L - stacks.Stacks.Sum(s => s.Value), graph.Nodes[0].Self);
    }

    [Fact]
    public async Task The_node_limit_truncates_a_flame_graph_over_the_api()
    {
        var data = await ProfilesAsync();

        var graph = await FlameGraphAsync(data, $"type=cpu:nanoseconds&from={Q(Pr0.AddHours(-1))}&to={Q(Pr0.AddHours(1))}&maxNodes=16");
        var functions = graph.GetProperty("functions").EnumerateArray()
            .Select(f => $"{graph.GetProperty("names")[f.GetProperty("name").GetInt32()].GetString()} {f.GetProperty("self").GetInt64()}/{f.GetProperty("total").GetInt64()}");

        // Fits under the floor of 16 nodes: nothing left out.
        Assert.False(graph.GetProperty("truncated").GetBoolean());
        Assert.Equal(["parse 65/65", "charge 50/50", "render 37/37", "idle 15/15", "gc 10/10", "main 0/177", "handle 0/102"], functions);
    }

    [Fact]
    public async Task A_series_sums_each_bucket_by_when_its_profiles_started()
    {
        var data = await ProfilesAsync();

        var series = await data.Client.GetFromJsonAsync<JsonElement>(
            $"/api/profiles/series?type=cpu:nanoseconds&service=checkout&from={Q(Pr0)}&to={Q(Pr0.AddMinutes(3))}&step=60", Ct);

        Assert.Equal(60, series.GetProperty("step").GetInt64());
        Assert.Equal(
            ["12:00:00 100", "12:01:00 27"],
            series.GetProperty("points").EnumerateArray().Select(p => $"{p.GetProperty("time").GetDateTimeOffset().UtcDateTime:HH:mm:ss} {p.GetProperty("value").GetInt64()}"));

        var traced = await data.Profiles.ReadSeriesAsync(
            new ProfileFilter { Type = "cpu", Unit = "nanoseconds", TraceId = P0Trace, From = Pr0, To = Pr0.AddMinutes(3) }, TimeSpan.FromMinutes(1), Ct);
        Assert.Equal([(Pr0, 40L), (Pr0.AddMinutes(1), 5L)], traced.Select(p => (p.Time, p.Value)));
    }

    [Theory]
    [InlineData("type=cpu", "type")]
    [InlineData("", "type")]
    [InlineData("type=cpu:nanoseconds&traceId=abc", "traceId")]
    [InlineData("type=cpu:nanoseconds&spanId=00000000000000000", "spanId")]
    public async Task A_flame_graph_without_a_type_or_with_a_malformed_id_is_a_400(string query, string field)
    {
        var data = await ProfilesAsync();

        var response = await data.Client.GetAsync($"/api/profiles/flamegraph?{query}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task A_pprof_profile_posted_is_stored_with_its_span_links()
    {
        var data = Backend.New();
        using var body = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "cpu.pb.gz")));

        var response = await data.Server.CreateClient().PostAsync("/ingest/pprof?service=api&environment=prod&label.pod=p-1", body, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(10, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ingested").GetInt32());
        var range = $"from={Q(Pr0.AddHours(-1))}&to={Q(Pr0.AddHours(1))}";
        var graph = await FlameGraphAsync(data, $"type=cpu:nanoseconds&service=api&{range}");
        Assert.Equal(130_000_000, graph.GetProperty("total").GetInt64());
        var inSpan = await FlameGraphAsync(data, $"type=cpu:nanoseconds&service=api&spanId={P0Span}&{range}");
        Assert.Equal("total 60000000/0; -main.main 60000000/0; --main.handle 60000000/0; ---main.parse 60000000/60000000", Render(inSpan));
        var samples = await FlameGraphAsync(data, $"type=samples:count&{range}");
        Assert.Equal(13, samples.GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task Otlp_profiles_over_http_and_grpc_are_stored()
    {
        var data = Backend.New();

        var http = await data.Server.CreateClient().PostAsync("/v1development/profiles", ProfileIngestTests.Protobuf(ProfileIngestTests.Request("http")), Ct);
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        var grpc = await OtlpGrpcTests.Invoker(data.Server).AsyncUnaryCall(OtlpGrpc.ExportProfiles, null, new(cancellationToken: Ct), ProfileIngestTests.Request("grpc"));
        Assert.Null(grpc.PartialSuccess);

        foreach (var service in new[] { "http", "grpc" })
        {
            var graph = await FlameGraphAsync(data, $"type=cpu:nanoseconds&service={service}&from={Q(ProfileIngestTests.T0.AddHours(-1))}&to={Q(ProfileIngestTests.T0.AddHours(1))}");
            Assert.Equal("total 150/0; -main 150/0; --work 150/150", Render(graph));
            var linked = await FlameGraphAsync(data, $"type=cpu:nanoseconds&service={service}&traceId={ProfileIngestTests.TraceId}&from={Q(ProfileIngestTests.T0.AddHours(-1))}");
            Assert.Equal(100, linked.GetProperty("total").GetInt64());
        }
    }

    [Fact]
    public async Task Retention_removes_profiles_older_than_their_limit()
    {
        var data = Backend.New();
        var now = DateTimeOffset.UtcNow;
        await Backend.SeedAsync(data, new[] { Sample("old", now.AddDays(-10), 1, "main;old") }, new[] { Sample("new", now.AddHours(-1), 2, "main;new") });

        await data.Store.ApplyRetentionAsync(new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(3) }, now, Ct);

        var graph = await FlameGraphAsync(data, $"type=cpu:nanoseconds&service=checkout&from={Q(now.AddDays(-30))}&to={Q(now.AddDays(1))}");
        Assert.Equal("total 2/0; -main 2/0; --new 2/2", Render(graph));
    }

    // Some integrations label samples with span_id only: a span link (trace and span id) finds them by the span id.
    [Fact]
    public async Task A_span_link_finds_samples_labelled_with_only_the_span_id()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data, new[]
        {
            Sample("s", Pr0, 4, "main;spanned", duration: TimeSpan.FromSeconds(10), spanId: P0Span),
            Sample("s", Pr0, 6, "main;traced", duration: TimeSpan.FromSeconds(10), traceId: P0Trace, spanId: P0Span),
            Sample("s", Pr0, 9, "main;other", duration: TimeSpan.FromSeconds(10), traceId: P0Trace, spanId: P0OtherSpan),
        });
        var range = $"from={Q(Pr0.AddHours(-1))}&to={Q(Pr0.AddHours(1))}";

        var span = await FlameGraphAsync(data, $"type=cpu:nanoseconds&traceId={P0Trace}&spanId={P0Span}&{range}");
        var trace = await FlameGraphAsync(data, $"type=cpu:nanoseconds&traceId={P0Trace}&{range}");

        Assert.Equal("total 10/0; -main 10/0; --spanned 4/4; --traced 6/6", Render(span));
        Assert.Equal("total 15/0; -main 15/0; --other 9/9; --traced 6/6", Render(trace));
        var series = await data.Profiles.ReadSeriesAsync(
            new ProfileFilter { Type = "cpu", Unit = "nanoseconds", TraceId = P0Trace, SpanId = P0Span, From = Pr0, To = Pr0.AddMinutes(1) }, TimeSpan.FromMinutes(1), Ct);
        Assert.Equal([(Pr0, 10L)], series.Select(p => (p.Time, p.Value)));
    }

    // The probe: distinct stacks of 1024 frames of 512-character names (20 small pprof requests of them) made one flame
    // graph read take 4.2 GB, the stores returning every top stack's frames before the frame limit applied. The stores
    // now pick the stacks within the size budget from their stored sizes and read only those stacks' frames, and the
    // names read are shared.
    [Fact]
    public async Task A_flame_graph_of_deep_stacks_of_long_names_reads_only_the_stacks_within_its_size_budget()
    {
        var data = Backend.New();
        var names = Enumerable.Range(0, 1023).Select(i => $"{i:D4}{new string('n', 508)}").ToArray();
        var samples = Enumerable.Range(0, 48)
            .Select(i => Sample("deep", Pr0, 1000 - i, string.Join(';', [$"{i:D4}{new string('r', 508)}", .. names])))
            .ToArray();
        await Backend.SeedAsync(data, samples[..24], samples[24..]);
        var size = samples[0].StackSize;
        Assert.Equal(1024u * (512 + FlameGraph.FrameOverhead), size);
        var filter = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };
        const long budget = 4 * 1024 * 1024;

        // Counted on the read's own thread: tests running alongside allocate on others (#299). The timeout turns a
        // deadlock of the one-thread context (a read blocking on its own async work) into a failure, not a hung job.
        var (stacks, allocated) = await ThreadAllocations.MeasureAsync(() => data.Profiles.ReadStacksAsync(filter, FlameGraph.MaxStacks, budget, Ct))
            .WaitAsync(TimeSpan.FromMinutes(2), Ct);
        // Reported, so CI shows each backend's number (ClickHouse's can't be measured without Docker).
        var measured = $"{GetType().Name}: {allocated:N0} bytes allocated reading {stacks.Stacks.Count} of 48 stacks";
        if (Backend is ClickHouseBackend or MigratedBackend)
        {
            ClickHouseQueryLog.Note("Flame graph of deep stacks (#299)", measured);
        }
        else
        {
            TestContext.Current.TestOutputHelper?.WriteLine(measured);
        }

        Assert.Equal((int)(budget / size), stacks.Stacks.Count);
        Assert.Equal(Enumerable.Range(0, stacks.Stacks.Count).Select(i => 1000L - i), stacks.Stacks.Select(s => s.Value));
        Assert.Equal((48L, Enumerable.Range(0, 48).Sum(i => 1000L - i)), (stacks.StackCount, stacks.Total));
        Assert.True(FlameGraph.Build(stacks, cancellationToken: Ct).Truncated);
        // Each name read is one string, however many stacks hold it.
        Assert.Equal(stacks.Stacks.Count + 1023, stacks.Stacks.SelectMany(s => s.Stack).Distinct(ReferenceEqualityComparer.Instance).Count());
        // The stacks read are 7 × 512 Ki characters (1 MiB each); the 41 others were never read. Each name read is a new
        // string, made on the read's thread by the drivers' synchronous Read (their ReadAsync calls it) or GetFieldValue.
        // The lower bounds catch the count losing most of the read, as when a driver moves that work off the thread; they
        // can't see extra frames read off the thread while the names are still read on it.
        const long nameBytes = 512L * sizeof(char);
        const long stackBytes = 1024L * nameBytes;
        if (Backend is ClickHouseBackend or MigratedBackend or ShreddedEmbeddedBackend)
        {
            // Every frame of each stack read: ClickHouse stores names, and Shredded's first seal, which holds these top
            // stacks, writes the format from before frame ids (stacks of names). From the 7 stacks to 32 MiB, two-thirds of
            // all 48 stacks' frames: ClickHouse measures 19.2 MB (BinaryReader.ReadString building each name in
            // StringBuilder chunks), 75% headroom, and Shredded 7.8 MB, while a read of about 32 stacks' frames or more
            // fails (all 48: 52.5 MB on embedded before frame ids).
            Assert.InRange(allocated, stacks.Stacks.Count * stackBytes, 32 * stackBytes - 1);
        }
        else
        {
            // Frame ids (#280): each distinct name read once, the 1,023 the stacks share and the 7 roots (1.05 MB). Up to
            // 4 MiB: Embedded, Sealed, Bloom, Compacted and Archived all measure 1.78 MB, so 2.3× headroom, while reading
            // the names once per frame (the 7 stacks' 7 MiB, as before frame ids) fails.
            Assert.InRange(allocated, (stacks.Stacks.Count + 1023) * nameBytes, 4 * 1024 * 1024 - 1);
        }
    }

    // Past the call tree's node limit a stack stops at its last node (FlameGraphTests has the probe): every backend
    // returns the stacks in the same order, so the same stacks are cut.
    [Fact]
    public async Task The_call_tree_limit_cuts_the_same_stacks_on_every_backend()
    {
        var data = Backend.New();
        await Backend.SeedAsync(
            data,
            new[] { Sample("x", Pr0, 40, "a;b;c"), Sample("x", Pr0, 30, "d;e;f"), Sample("x", Pr0, 25, "g;h") },
            new[] { Sample("y", Pr0, 20, "a;b;z"), Sample("y", Pr0, 10, "a;q") });
        var filter = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };

        var stacks = await data.Profiles.ReadStacksAsync(filter, 10, FlameGraph.MaxStackSize, Ct);
        var graph = FlameGraph.Build(stacks, maxTreeNodes: 7, cancellationToken: Ct);

        // total, a, b, c, d, e and f: g;h is cut before its root, a;b;z after b and a;q after a.
        Assert.Equal(
            "total 125/0; -a 70/0; --b 60/0; ---c 40/40; -d 30/0; --e 30/0; ---f 30/30",
            string.Join("; ", graph.Nodes.Select(n => $"{new string('-', Depth(graph, n))}{graph.Names[n.Name]} {n.Total}/{n.Self}")));
        Assert.True(graph.Truncated);
        // The functions count the first 7 names read (a to g): h, z and q are left out.
        Assert.Equal(
            [("c", 40L, 40L), ("f", 30L, 30L), ("a", 0L, 70L), ("b", 0L, 60L), ("d", 0L, 30L), ("e", 0L, 30L), ("g", 0L, 25L)],
            graph.Functions.Select(f => (graph.Names[f.Name], f.Self, f.Total)));
    }

    private static int Depth(FlameGraph graph, FlameNode node)
    {
        var depth = 0;
        for (var p = node.Parent; p >= 0; p = graph.Nodes[p].Parent)
        {
            depth++;
        }

        return depth;
    }

    // A stack's size counts UTF-8 bytes (é 2, the emoji 4), as stored with it: every store cuts at the same stack. Rows of
    // one stack in two profiles count its size once.
    [Fact]
    public async Task A_stacks_size_is_its_names_utf8_bytes_plus_a_frame_overhead()
    {
        var data = Backend.New();
        await Backend.SeedAsync(
            data,
            new[] { Sample("x", Pr0, 9, "main;é\U0001F600"), Sample("x", Pr0, 5, "main;b") },
            new[] { Sample("y", Pr0, 9, "main;é\U0001F600") });
        var filter = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };
        var first = 4 + 6 + (2 * FlameGraph.FrameOverhead);
        Assert.Equal((uint)first, ProfileSample.SizeOf(["main", "é\U0001F600"]));

        var exact = await data.Profiles.ReadStacksAsync(filter, 10, first, Ct);
        var under = await data.Profiles.ReadStacksAsync(filter, 10, first - 1, Ct);
        var both = await data.Profiles.ReadStacksAsync(filter, 10, first + 5 + (2 * FlameGraph.FrameOverhead), Ct);

        Assert.Equal(["main;é\U0001F600 18"], exact.Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}"));
        Assert.Empty(under.Stacks);
        Assert.Equal((23L, 2L), (under.Total, under.StackCount));
        Assert.Equal(["main;é\U0001F600 18", "main;b 5"], both.Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}"));
        // Names are shared: both stacks' "main" is one string.
        Assert.Same(both.Stacks[0].Stack[0], both.Stacks[1].Stack[0]);
    }

    // Sums of values (stored before ingest dropped values past 2^53, or many of them) clamp to 2^53 in every read and
    // both stores, rather than failing (DuckDB's BIGINT cast) or wrapping (ClickHouse's Int64 sum).
    [Fact]
    public async Task Sums_past_2_pow_53_are_clamped_the_same_in_every_read()
    {
        var data = Backend.New();
        var max = ProfileSample.MaxValue;
        await Backend.SeedAsync(
            data,
            new[] { Sample("x", Pr0, long.MaxValue, "main;big"), Sample("x", Pr0, long.MaxValue, "main;big") },
            new[] { Sample("y", Pr0, long.MaxValue, "main;big"), Sample("y", Pr0, max, "main;other"), Sample("z", Pr0, 5, "main;small") });
        var range = $"from={Q(Pr0.AddHours(-1))}&to={Q(Pr0.AddHours(1))}";

        var types = await data.Client.GetFromJsonAsync<JsonElement>($"/api/profiles/types?{range}", Ct);
        var graph = await FlameGraphAsync(data, $"type=cpu:nanoseconds&{range}");
        var series = await data.Client.GetFromJsonAsync<JsonElement>($"/api/profiles/series?type=cpu:nanoseconds&{range}&step=3600", Ct);
        var stacks = await data.Profiles.ReadStacksAsync(new ProfileFilter { Type = "cpu", Unit = "nanoseconds", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) }, 10, FlameGraph.MaxStackSize, Ct);

        Assert.Equal(max, Assert.Single(types.GetProperty("types").EnumerateArray()).GetProperty("total").GetInt64());
        Assert.Equal($"total {max}/0; -main {max}/0; --big {max}/{max}; --other {max}/{max}; --small 5/5", Render(graph));
        Assert.Equal([max], series.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("value").GetInt64()));
        Assert.Equal((max, 3L), (stacks.Total, stacks.StackCount));
        // Ordered by the unclamped sums, then stack id: big (3 × Int64.MaxValue) before other (2^53).
        Assert.Equal([$"main;big {max}", $"main;other {max}", "main;small 5"], stacks.Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}"));
    }

    [Fact]
    public async Task A_flame_graph_of_thousands_of_stacks_is_the_same_when_it_spills()
    {
        // 3,000 stacks, stack n sampled twice (in two batches) for n in all, the top 100 read: the total and the stack
        // count are every stack's, also when the aggregations by stack spill to disk (#320).
        const int count = 3000;
        ProfileSample[] Samples(string profile) =>
            [.. Enumerable.Range(1, count).Select(n => Sample(profile, Pr0, n, $"main;f{n:D4}"))];
        var data = Backend.New();
        await Backend.SeedAsync(data, Samples("a"), Samples("b"));
        var filter = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };

        var stacks = await data.Profiles.ReadStacksAsync(filter, maxStacks: 100, FlameGraph.MaxStackSize, Ct);

        Assert.Equal(((long)count * (count + 1), (long)count), (stacks.Total, stacks.StackCount));
        Assert.Equal(Enumerable.Range(count - 99, 100).Reverse().Select(n => $"main;f{n:D4} {2 * n}"),
            stacks.Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}"));

        // ClickHouse: the same stacks when every aggregation by stack spills (two-level from its first key, so a few
        // thousand stacks spill at 1 byte).
        if (data.Profiles is ClickHouseEventStore clickHouse)
        {
            var spillBytes = clickHouse.ProfileSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.ProfileSpillBytes = 1;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                Assert.Equal(JsonSerializer.Serialize(stacks), JsonSerializer.Serialize(await data.Profiles.ReadStacksAsync(filter, maxStacks: 100, FlameGraph.MaxStackSize, Ct)));
            }
            finally
            {
                clickHouse.ProfileSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, spillBytes: 1, expected: 1, Ct));
            Assert.True(spill.AggregationParts > 0, spill.ToString());
            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} flame graph, aggregations spilling", spill.ToString());

            // The total, the stack count and the ranking come from one read of the samples (#320), with the server's one
            // snapshot of the table or without it (as for a server that refuses it): a sample stamped an hour ahead counts
            // in the stacks, the total and the count alike either way.
            await ((IProfileStore)clickHouse).AppendAsync([Sample("c", Pr0, 1_000_000, "main;late") with { IngestedAt = DateTimeOffset.UtcNow.AddHours(1) }], Ct);
            foreach (var snapshot in new[] { true, false })
            {
                var sent = new List<IReadOnlyDictionary<string, object>>();
                clickHouse.ProfileStacksSent = (_, settings) => sent.Add(settings);
                clickHouse.AskForSharedSnapshot = snapshot;
                ProfileStacks late;
                try
                {
                    late = await data.Profiles.ReadStacksAsync(filter, maxStacks: 100, FlameGraph.MaxStackSize, Ct);
                }
                finally
                {
                    clickHouse.ProfileStacksSent = null;
                    clickHouse.AskForSharedSnapshot = true;
                }

                // Asked for: taken (one query), or refused and sent again without it. Not asked for: never sent.
                var refused = sent.Count == 2;
                Assert.True(snapshot
                    ? Equals(sent[0].GetValueOrDefault(ClickHouseEventStore.SharedSnapshotSetting), 1) && (sent.Count == 1 || !sent[1].ContainsKey(ClickHouseEventStore.SharedSnapshotSetting))
                    : sent.Count == 1 && !sent[0].ContainsKey(ClickHouseEventStore.SharedSnapshotSetting), string.Join("; ", sent.Select(s => string.Join(", ", s.Keys))));
                Assert.Equal((stacks.Total + 1_000_000, stacks.StackCount + 1, "main;late 1000000"),
                    (late.Total, late.StackCount, $"{string.Join(";", late.Stacks[0].Stack)} {late.Stacks[0].Value}"));
                Assert.Equal(stacks.Stacks.Take(99).Select(s => s.Value), late.Stacks.Skip(1).Select(s => s.Value));
                if (snapshot)
                {
                    ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} flame graph, shared snapshot", refused ? "refused" : "taken");
                }
            }
        }
    }

    [Fact]
    public async Task Scoped_profiles_read_only_what_a_policy_on_where_they_were_sent_from_allows()
    {
        var data = await ProfilesAsync();
        var store = data.Server.Services.GetRequiredService<StoreReads>().Profiles;
        IProfileQuery Scoped(string filter, params string[] hidden) =>
            new ScopedProfileQuery(store, new FixedAccessScope(AccessScope.Of([new AccessRule(1, "Scope", filter, hidden)])));
        var types = new ProfileTypeQuery { From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };
        var cpu = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", From = Pr0.AddHours(-1), To = Pr0.AddHours(1) };
        static IEnumerable<string> Types(IReadOnlyList<ProfileTypeInfo> found) => found.Select(t => $"{t.Service} {t.Type} {t.Profiles} {t.Total}");
        static IEnumerable<string> Stacks(ProfileStacks stacks) => stacks.Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}").Prepend($"total {stacks.Total}");

        // By service: billing's profile alone, in the types, the flame graph and the series.
        var billing = Scoped("@Service = 'billing'");
        Assert.Equal(["billing cpu 1 50"], Types(await billing.ListProfileTypesAsync(types, Ct)));
        Assert.Equal(["total 50", "main;charge 50"], Stacks(await billing.ReadStacksAsync(cpu, 100, FlameGraph.MaxStackSize, Ct)));
        Assert.Equal([(Pr0.AddMinutes(1), 50L)], (await billing.ReadSeriesAsync(cpu with { From = Pr0, To = Pr0.AddMinutes(3) }, TimeSpan.FromMinutes(1), Ct)).Select(p => (p.Time, p.Value)));

        // By resource attribute, environment and time: checkout's profiles from 12:01 on (c, e and the wall profile f).
        var later = Scoped("@Resource.service.name = 'checkout' and @Environment = 'prod' and @Timestamp >= '2026-12-03T12:01:00Z'");
        Assert.Equal(["checkout cpu 2 27", "checkout wall 1 99"], Types(await later.ListProfileTypesAsync(types, Ct)));
        Assert.Equal(27, (await later.ReadStacksAsync(cpu, 100, FlameGraph.MaxStackSize, Ct)).Total);
        Assert.Equal([(Pr0.AddMinutes(1), 27L)], (await later.ReadSeriesAsync(cpu with { From = Pr0, To = Pr0.AddMinutes(3) }, TimeSpan.FromMinutes(1), Ct)).Select(p => (p.Time, p.Value)));

        // A function of the timestamp (it reads the column without naming it otherwise).
        Assert.Empty(await Scoped("hour_of_day(@Timestamp) = 11").ListProfileTypesAsync(types, Ct));
        Assert.Equal(4, (await Scoped("hour_of_day(@Timestamp) = 12 and day_of_week(@Timestamp) = 4").ListProfileTypesAsync(types, Ct)).Count);

        // Nothing allowed: nothing. Hidden attributes alone take nothing from profiles.
        Assert.Empty(await Scoped("@Service = 'nobody'").ListProfileTypesAsync(types, Ct));
        Assert.Equal(4, (await Scoped("", "Email").ListProfileTypesAsync(types, Ct)).Count);

        // A filter on anything samples don't have (an attribute) can't be applied to them: refused.
        var tenant = Scoped("Tenant = 'a' and @Service = 'billing'");
        await Assert.ThrowsAsync<AccessDeniedException>(() => tenant.ListProfileTypesAsync(types, Ct));
        await Assert.ThrowsAsync<AccessDeniedException>(() => tenant.ReadStacksAsync(cpu, 100, FlameGraph.MaxStackSize, Ct));
        await Assert.ThrowsAsync<AccessDeniedException>(() => tenant.ReadSeriesAsync(cpu, TimeSpan.FromMinutes(1), Ct));
    }

    private static string Q(DateTimeOffset time) => Uri.EscapeDataString(time.ToString("O", CultureInfo.InvariantCulture));

    private static async Task<JsonElement> FlameGraphAsync(Dataset data, string query)
    {
        var response = await data.Client.GetAsync($"/api/profiles/flamegraph?{query}", Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>The flame graph's nodes in order, each as its depth in dashes, name, total/self.</summary>
    private static string Render(JsonElement graph)
    {
        var names = graph.GetProperty("names").EnumerateArray().Select(n => n.GetString()).ToList();
        var nodes = graph.GetProperty("nodes").EnumerateArray().ToList();
        int Depth(JsonElement node) => node.GetProperty("parent").GetInt32() is var p && p < 0 ? 0 : 1 + Depth(nodes[p]);
        return string.Join("; ", nodes.Select(n =>
            $"{new string('-', Depth(n))}{names[n.GetProperty("name").GetInt32()]} {n.GetProperty("total").GetInt64()}/{n.GetProperty("self").GetInt64()}"));
    }

    private static ProfileSample Sample(
        string profile, DateTimeOffset start, long value, string stack, string type = "cpu", string unit = "nanoseconds", string service = "checkout",
        TimeSpan? duration = null, string? traceId = null, string? spanId = null) => new()
        {
            Timestamp = start,
            EndTime = start + (duration ?? TimeSpan.Zero),
            Service = service,
            Environment = "prod",
            Type = type,
            Unit = unit,
            Stack = stack.Split(';'),
            Value = value,
            TraceId = traceId,
            SpanId = spanId,
            Labels = new Dictionary<string, string> { ["thread"] = "t-1" },
            Resource = new Dictionary<string, string> { ["service.name"] = service },
            ProfileId = profile,
            IngestedAt = Pr0.AddMinutes(10),
        };

    /// <summary>
    /// Three batches (sealed apart where the backend seals): checkout cpu profiles a (12:00:00, 10 s), c (12:01:00, 10 s)
    /// and e (12:01:50, 20 s), an alloc_space snapshot b and a wall profile f; billing's cpu profile d.
    /// </summary>
    private Task<Dataset> ProfilesAsync()
    {
        var tenSeconds = TimeSpan.FromSeconds(10);
        return Backend.DatasetAsync(
            "profiles",
            new[]
            {
                Sample("a", Pr0, 40, "main;handle;parse", duration: tenSeconds, traceId: P0Trace, spanId: P0Span),
                Sample("a", Pr0, 20, "main;handle;parse", duration: tenSeconds),
                Sample("a", Pr0, 30, "main;handle;render", duration: tenSeconds),
                Sample("a", Pr0, 10, "main;gc", duration: tenSeconds),
                Sample("b", Pr0, 1000, "main;handle;alloc", type: "alloc_space", unit: "bytes"),
            },
            new[]
            {
                Sample("c", Pr0.AddSeconds(60), 5, "main;handle;parse", duration: tenSeconds, traceId: P0Trace, spanId: P0OtherSpan),
                Sample("c", Pr0.AddSeconds(60), 15, "main;idle", duration: tenSeconds),
                Sample("d", Pr0.AddSeconds(60), 50, "main;charge", service: "billing", duration: tenSeconds),
            },
            new[]
            {
                Sample("e", Pr0.AddSeconds(110), 7, "main;handle;render", duration: TimeSpan.FromSeconds(20)),
                Sample("f", Pr0.AddSeconds(120), 99, "main;sleep", type: "wall", duration: tenSeconds),
            });
    }
}
