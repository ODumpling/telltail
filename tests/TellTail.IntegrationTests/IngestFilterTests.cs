using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Filters;
using TellTail.Data;
using TellTail.Data.Users;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Ingest filters: global (<c>/api/ingest-filters</c>) and per key (<c>/api/apikeys/{id}/ingest-filters</c>).</summary>
public sealed class IngestFilterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Global_drop_filters_drop_matching_events_from_every_http_format_but_not_spans()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var filters = new[]
        {
            new { filter = "RequestPath = '/health'", mode = "drop" },
            new { filter = "@Message like '%heartbeat%'", mode = "drop" },
        };
        var saved = await admin.PutAsJsonAsync("/api/ingest-filters", new { filters }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var dto = (await admin.GetFromJsonAsync<IngestFilterEndpoints.IngestFiltersDto>("/api/ingest-filters", Ct))!;
        Assert.Equal([("RequestPath = '/health'", "drop"), ("@Message like '%heartbeat%'", "drop")], dto.Filters.Select(f => (f.Filter, f.Mode)));

        var run = Run();
        var ingest = factory.CreateClient();
        var json = $$"""
            [{"message":"GET /health","RequestPath":"/health","Run":"{{run}}"},
             {"message":"GET /orders","RequestPath":"/orders","Run":"{{run}}"}]
            """;
        var response = await ingest.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var clef = $$"""
            {"@t":"2026-12-06T10:00:00Z","@m":"heartbeat ok","Run":"{{run}}"}
            {"@t":"2026-12-06T10:00:01Z","@m":"order placed","Run":"{{run}}"}
            """;
        response = await ingest.PostAsync("/ingest/clef", new StringContent(clef), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var gelf = $$"""{"version":"1.1","host":"h","short_message":"heartbeat from gelf","_Run":"{{run}}"}""";
        Assert.Equal(HttpStatusCode.Accepted, (await ingest.PostAsync("/ingest/gelf", new StringContent(gelf), Ct)).StatusCode);

        var otlp = OtlpIngestTests.Request(run);
        otlp.ResourceLogs[0].ScopeLogs[0].LogRecords[0].Body = new() { StringValue = "otlp heartbeat" };
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(otlp), Ct)).StatusCode);
        var grpc = OtlpIngestTests.Request(run);
        grpc.ResourceLogs[0].ScopeLogs[0].LogRecords[0].Body = new() { StringValue = "grpc heartbeat" };
        await OtlpGrpcTests.Invoker(factory).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), grpc);

        Assert.Equal(["GET /orders", "order placed"], (await EventsOfRun(factory, run)).Select(e => e.Message).Order());

        // Spans aren't filtered, even by a filter that would match their attributes.
        var traceId = OtlpTraceTests.NewTraceId();
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/traces/{traceId}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Global_keep_filters_keep_only_matching_events()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var filters = new[]
        {
            new { filter = "@Level in ['Warning', 'Error', 'Fatal']", mode = "keep" },
            new { filter = "Audit = true", mode = "keep" },
            new { filter = "Noisy = true", mode = "drop" },
        };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters }, Ct)).StatusCode);

        var run = Run();
        var json = $$"""
            [{"message":"info","level":"Information","Run":"{{run}}"},
             {"message":"audited info","level":"Information","Audit":true,"Run":"{{run}}"},
             {"message":"error","level":"Error","Run":"{{run}}"},
             {"message":"noisy error","level":"Error","Noisy":true,"Run":"{{run}}"}]
            """;
        var response = await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal(["audited info", "error"], (await EventsOfRun(factory, run)).Select(e => e.Message).Order());
    }

    [Fact]
    public async Task Key_filters_apply_after_the_global_ones_to_events_sent_with_that_key()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "checkout" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;

        var global = new[] { new { filter = "Debug = true", mode = "drop" } };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = global }, Ct)).StatusCode);
        var own = new[] { new { filter = "Area = 'checkout'", mode = "keep" }, new { filter = "starts_with(Path, '/internal')", mode = "drop" } };
        var saved = await admin.PutAsJsonAsync($"/api/apikeys/{created.ApiKey.Id}/ingest-filters", new { filters = own }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var listed = Assert.Single((await admin.GetFromJsonAsync<List<ApiKeyEndpoints.ApiKeyDto>>("/api/apikeys", Ct))!);
        Assert.Equal([("Area = 'checkout'", "keep"), ("starts_with(Path, '/internal')", "drop")], listed.IngestFilters.Select(f => (f.Filter, f.Mode)));

        var run = Run();
        var json = $$"""
            [{"message":"checkout","Area":"checkout","Run":"{{run}}"},
             {"message":"checkout debug","Area":"checkout","Debug":true,"Run":"{{run}}"},
             {"message":"checkout internal","Area":"checkout","Path":"/internal/ping","Run":"{{run}}"},
             {"message":"catalog","Area":"catalog","Run":"{{run}}"}]
            """;
        var withKey = factory.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.OK, (await withKey.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        var events = await EventsOfRun(factory, run);
        Assert.Equal(["checkout"], events.Where(e => e.ApiKeyId is not null).Select(e => e.Message));
        Assert.Equal(["catalog", "checkout", "checkout internal"], events.Where(e => e.ApiKeyId is null).Select(e => e.Message).Order());
    }

    [Fact]
    public async Task Dropped_events_are_counted_by_scope_and_mode()
    {
        await using var factory = new TellTailFactory();
        var meters = factory.Services.GetRequiredService<IMeterFactory>();
        var counts = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Name == "telltail.ingest.events.filtered")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var tag = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
            counts.AddOrUpdate($"{tag["scope"]}/{tag["mode"]}", value, (_, total) => total + value);
        });
        listener.Start();

        var admin = factory.CreateAuthenticatedClient();
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "k" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = new[] { new { filter = "Drop = true", mode = "drop" } } }, Ct);
        await admin.PutAsJsonAsync($"/api/apikeys/{created.ApiKey.Id}/ingest-filters", new { filters = new[] { new { filter = "Keep = true", mode = "keep" } } }, Ct);

        var withKey = factory.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        var json = """[{"message":"a","Drop":true},{"message":"b","Drop":true},{"message":"c"},{"message":"d","Keep":true}]""";
        Assert.Equal(HttpStatusCode.OK, (await withKey.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        Assert.Equal(2, counts["global/drop"]);
        Assert.Equal(1, counts["key/keep"]);
        Assert.Equal(2, counts.Count);
    }

    [Fact]
    public async Task Syslog_listener_events_go_through_the_global_filters()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
        });
        var admin = factory.CreateAuthenticatedClient();
        var filters = new[] { new { filter = "@Service = 'cron'", mode = "drop" } };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters }, Ct)).StatusCode);

        var run = Run();
        var endPoint = factory.Services.GetRequiredService<SyslogListeners>().EndPoints[0];
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes($"<14>1 - host cron - - - tick {run}"), endPoint, Ct);
        await udp.SendAsync(Encoding.UTF8.GetBytes($"<14>1 - host app - - - started {run}"), endPoint, Ct);

        Assert.Equal([$"started {run}"], (await WaitForMessagesContaining(admin, run)).Select(e => e.Message));
    }

    [Fact]
    public async Task Gelf_listener_events_go_through_the_global_filters()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:0:Port"] = "0",
            ["Ingest:Gelf:Listeners:0:Address"] = "127.0.0.1",
        });
        var admin = factory.CreateAuthenticatedClient();
        var filters = new[] { new { filter = "Noisy = true", mode = "drop" } };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters }, Ct)).StatusCode);

        var run = Run();
        var endPoint = factory.Services.GetRequiredService<GelfListeners>().EndPoints[0];
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes($$"""{"version":"1.1","host":"h","short_message":"noisy {{run}}","_Noisy":true}"""), endPoint, Ct);
        await udp.SendAsync(Encoding.UTF8.GetBytes($$"""{"version":"1.1","host":"h","short_message":"quiet {{run}}"}"""), endPoint, Ct);

        Assert.Equal([$"quiet {run}"], (await WaitForMessagesContaining(admin, run)).Select(e => e.Message));
    }

    [Fact]
    public async Task Filters_that_change_case_do_so_as_the_store_does()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var filters = new[]
        {
            new { filter = "@Message ci_contains 'HEARTBEAT'", mode = "drop" },
            new { filter = "lower(Area) = 'internal'", mode = "drop" },
        };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters }, Ct)).StatusCode);

        var run = Run();
        var json = $$"""
            [{"message":"Heartbeat ok","Run":"{{run}}"},
             {"message":"from inside","Area":"INTERNAL","Run":"{{run}}"},
             {"message":"order placed","Area":"Checkout","Run":"{{run}}"}]
            """;
        var response = await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal(["order placed"], (await EventsOfRun(factory, run)).Select(e => e.Message));
    }

    [Fact]
    public async Task Filters_that_change_case_wait_for_the_stores_mapping_once_then_use_it_when_it_arrives()
    {
        // A store whose case mapping isn't read yet (a slow ClickHouse): it then arrives without any non-ASCII mappings,
        // so "CAFÉ" stays "cafÉ" where the embedded store's mapping makes it "café".
        var clock = new OffsetTime();
        var read = new TaskCompletionSource<CaseMapping>(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingCaseMapping? store = null;
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IEventQuery>(sp => store = new PendingCaseMapping(sp.GetRequiredService<DuckDbEventStore>(), read.Task)));
        var admin = factory.CreateAuthenticatedClient();
        var filters = new[] { new { filter = "@Message ci_contains 'é'", mode = "drop" } };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters }, Ct)).StatusCode);

        var ingest = factory.CreateClient();
        async Task<(List<string?> Kept, TimeSpan Took)> SendAsync()
        {
            var run = Run();
            var json = $$"""[{"message":"CAFÉ","Run":"{{run}}"},{"message":"Café","Run":"{{run}}"},{"message":"tea","Run":"{{run}}"}]""";
            var started = Stopwatch.GetTimestamp();
            var response = await ingest.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
            var took = Stopwatch.GetElapsedTime(started);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return ([.. (await EventsOfRun(factory, run)).Select(e => e.Message).Order(StringComparer.Ordinal)], took);
        }

        // The first compile waits (2 s at most), then uses the embedded store's mapping.
        var (kept, took) = await SendAsync();
        Assert.Equal(["tea"], kept);
        Assert.InRange(took, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(15));
        var reads = store!.Reads;
        Assert.True(reads > 0);

        // Compiled again after a second, while the read is still pending: without waiting.
        clock.Offset = TimeSpan.FromSeconds(1);
        (kept, took) = await SendAsync();
        Assert.Equal(["tea"], kept);
        Assert.True(took < TimeSpan.FromSeconds(1.5), $"took {took}");
        Assert.True(store.Reads > reads);

        // The read completes: the next compile (a second later) uses the store's mapping.
        read.SetResult(CaseMapping.FromCodePoints([], []));
        clock.Offset = TimeSpan.FromSeconds(2);
        (kept, _) = await SendAsync();
        Assert.Equal(["CAFÉ", "tea"], kept);

        // Exact now: cached for the refresh interval, not compiled again a second later.
        reads = store.Reads;
        clock.Offset = TimeSpan.FromSeconds(3);
        (kept, _) = await SendAsync();
        Assert.Equal(["CAFÉ", "tea"], kept);
        Assert.Equal(reads, store.Reads);
    }

    [Fact]
    public async Task Another_nodes_change_to_the_global_filters_applies_after_the_refresh_interval()
    {
        var clock = new OffsetTime();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<TimeProvider>(clock));
        var admin = factory.CreateAuthenticatedClient();
        var filters = new[] { new { filter = "A = true", mode = "drop" } };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters }, Ct)).StatusCode);

        var ingest = factory.CreateClient();
        async Task SendAsync(string run)
        {
            var json = $$"""[{"message":"a","A":true,"Run":"{{run}}"},{"message":"b","B":true,"Run":"{{run}}"}]""";
            var response = await ingest.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var first = Run();
        await SendAsync(first);
        Assert.Equal(["b"], (await EventsOfRun(factory, first)).Select(e => e.Message));

        // Another node saves: written straight to the metadata store, so this node's cache isn't invalidated.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var settings = await db.IngestFilterSettings.SingleAsync(Ct);
            settings.Filters = [new("B = true", IngestFilterMode.Drop)];
            await db.SaveChangesAsync(Ct);
        }

        var cached = Run();
        await SendAsync(cached);
        Assert.Equal(["b"], (await EventsOfRun(factory, cached)).Select(e => e.Message));

        clock.Offset = IngestFilters.RefreshInterval;
        var refreshed = Run();
        await SendAsync(refreshed);
        Assert.Equal(["a"], (await EventsOfRun(factory, refreshed)).Select(e => e.Message));
    }

    [Fact]
    public async Task A_keep_filter_that_no_longer_parses_makes_its_list_keep_every_event()
    {
        await using var factory = new TellTailFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var settings = await db.IngestFilterSettings.SingleAsync(Ct);
            settings.Filters = [new("Broken = ", IngestFilterMode.Keep), new("Area = 'a'", IngestFilterMode.Keep), new("Drop = true", IngestFilterMode.Drop)];
            await db.SaveChangesAsync(Ct);
        }

        factory.Services.GetRequiredService<IngestFilters>().Invalidate();
        var run = Run();
        var json = $$"""
            [{"message":"a","Area":"a","Run":"{{run}}"},
             {"message":"b","Area":"b","Run":"{{run}}"},
             {"message":"dropped","Area":"a","Drop":true,"Run":"{{run}}"}]
            """;
        var response = await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Without the broken filter, "b" would be dropped: an error never drops an event.
        Assert.Equal(["a", "b"], (await EventsOfRun(factory, run)).Select(e => e.Message).Order());
    }

    [Fact]
    public void A_filter_that_throws_while_tested_does_not_drop_the_event()
    {
        static bool Throws(TellTail.Core.Events.LogEvent _) => throw new InvalidOperationException("boom");
        var reported = new List<Exception>();

        // A drop filter that throws doesn't match; a keep filter that throws does.
        Assert.False(IngestFilters.Guard(Throws, onFailure: false, reported.Add)(null!));
        Assert.True(IngestFilters.Guard(Throws, onFailure: true, reported.Add)(null!));
        Assert.Equal(2, reported.Count);
        Assert.True(IngestFilters.Guard(_ => true, onFailure: false, reported.Add)(null!));
        Assert.Equal(2, reported.Count);
    }

    [Fact]
    public async Task Filters_are_validated_and_admin_only()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();

        var response = await admin.PutAsJsonAsync("/api/ingest-filters", new
        {
            filters = new[]
            {
                new { filter = "A = 1", mode = "drop" },
                new { filter = "A = ", mode = "drop" },
                new { filter = " ", mode = "keep" },
                new { filter = "B = 2", mode = "maybe" },
                new { filter = "select count(*)", mode = "drop" },
                new { filter = "A = 1", mode = "drop" },
            },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!;
        Assert.Equal(["filters[1]", "filters[2]", "filters[3]", "filters[4]", "filters[5]"], problem.Errors.Keys.Order());
        Assert.Contains("mode", problem.Errors["filters[3]"][0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("select", problem.Errors["filters[4]"][0], StringComparison.Ordinal);
        Assert.Empty((await admin.GetFromJsonAsync<IngestFilterEndpoints.IngestFiltersDto>("/api/ingest-filters", Ct))!.Filters);

        var tooMany = Enumerable.Range(0, IngestFilter.MaxKeyFilters + 1).Select(i => new { filter = $"N = {i}", mode = "drop" }).ToArray();
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "k" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        response = await admin.PutAsJsonAsync($"/api/apikeys/{created.ApiKey.Id}/ingest-filters", new { filters = tooMany }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("filters", (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors.Keys);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = tooMany }, Ct)).StatusCode);
        var longFilter = new[] { new { filter = new string('x', IngestFilter.MaxFilterLength + 1), mode = "drop" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = longFilter }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/apikeys/999/ingest-filters", new { filters = Array.Empty<object>() }, Ct)).StatusCode);

        var editor = factory.CreateAuthenticatedClient(Role.Editor);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync("/api/ingest-filters", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PutAsJsonAsync("/api/ingest-filters", new { filters = Array.Empty<object>() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PutAsJsonAsync(
            $"/api/apikeys/{created.ApiKey.Id}/ingest-filters", new { filters = Array.Empty<object>() }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_stored_filter_that_no_longer_parses_is_skipped_without_breaking_ingest()
    {
        await using var factory = new TellTailFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var settings = await db.IngestFilterSettings.SingleAsync(Ct);
            settings.Filters = [new("Broken = ", IngestFilterMode.Drop), new("Broken = ", IngestFilterMode.Keep), new("Drop = true", IngestFilterMode.Drop)];
            await db.SaveChangesAsync(Ct);
        }

        factory.Services.GetRequiredService<IngestFilters>().Invalidate();
        var run = Run();
        var json = $$"""[{"message":"kept","Run":"{{run}}"},{"message":"dropped","Drop":true,"Run":"{{run}}"}]""";
        var response = await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal(["kept"], (await EventsOfRun(factory, run)).Select(e => e.Message));
    }

    private static string Run() => Guid.NewGuid().ToString("N");

    /// <summary>The events whose message contains <paramref name="text"/>, once at least one has arrived (and a moment more, so dropped ones would show too).</summary>
    private static async Task<List<EventDto>> WaitForMessagesContaining(HttpClient client, string text)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while ((await MessagesContaining(client, text)).Count < 1 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Ct);
        }

        await Task.Delay(300, Ct);
        return await MessagesContaining(client, text);
    }

    private static async Task<List<EventDto>> MessagesContaining(HttpClient client, string text)
    {
        var filter = Uri.EscapeDataString($"@Message ci_contains '{text}'");
        return (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct))!.Events;
    }

    private static async Task<List<EventDto>> EventsOfRun(TellTailFactory factory, string run)
    {
        var page = await factory.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        return [.. page!.Events.Where(e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run)];
    }

    private sealed record ValidationProblem(Dictionary<string, string[]> Errors);

    /// <summary>The system clock moved forward by <see cref="Offset"/> (timers and timestamps unchanged).</summary>
    private sealed class OffsetTime : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
    }

    /// <summary>The embedded store, with its case mapping read by <paramref name="caseMapping"/> (counted in <see cref="Reads"/>).</summary>
    private sealed class PendingCaseMapping(IEventQuery store, Task<CaseMapping> caseMapping) : IEventQuery
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            store.SearchAsync(search, cancellationToken);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            store.AggregateAsync(aggregation, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            store.ListPropertiesAsync(sampleSize, cancellationToken);

        public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            return Read();

            // A new task for each read, as a store that reads again after a failure returns.
            async Task<CaseMapping> Read() => await caseMapping;
        }
    }
}
