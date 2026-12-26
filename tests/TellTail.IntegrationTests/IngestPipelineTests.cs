using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Ingest.Text;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Ingest → bounded queue → batch writer → store, against a controllable fake store.</summary>
public sealed class IngestPipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Full_queue_returns_429_with_retry_after_until_the_queue_drains()
    {
        var store = new FakeStore { Blocked = true };
        await using var server = Server(store, new() { ["Ingest:QueueCapacity"] = "2", ["Ingest:RetryAfter"] = "00:00:03" });
        var client = server.CreateClient();

        var first = PostJson(client, "a", "b");
        await store.AppendStarted.Task.WaitAsync(Ct);

        var json = await PostJson(client, "c");
        var clef = await client.PostAsync("/ingest/clef", new StringContent("""{"@t":"2026-12-03T10:00:00Z","@m":"d"}"""), Ct);
        var otlp = await client.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(OtlpIngestTests.Request("e")), Ct);
        Assert.Equal(8, Google.Rpc.Status.Parser.ParseFrom(await otlp.Content.ReadAsByteArrayAsync(Ct)).Code); // RESOURCE_EXHAUSTED
        var grpc = await Assert.ThrowsAsync<RpcException>(() =>
            OtlpGrpcTests.Invoker(server).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), OtlpIngestTests.Request("f")).ResponseAsync);
        Assert.Equal(StatusCode.Unavailable, grpc.StatusCode); // retryable, unlike RESOURCE_EXHAUSTED without RetryInfo

        foreach (var rejected in new[] { json, clef, otlp })
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(3), rejected.Headers.RetryAfter?.Delta);
        }

        store.Release();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostJson(client, "c")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await PostJson(client, "x", "y", "z")).StatusCode);
        Assert.Equal(["a", "b", "c"], store.Committed.Select(e => e.Message));
    }

    [Fact]
    public async Task Response_is_sent_only_after_commit_then_listeners_are_notified()
    {
        var store = new FakeStore { Blocked = true };
        var listener = new Listener();
        await using var server = Server(store, [], services => services.AddSingleton<ICommittedEventsListener>(listener));
        var client = server.CreateClient();

        // Acked while the listener holds the writer: a listener never delays the response (tests that read what one did
        // wait for it: TellTailFactory.IngestJsonAsync). Both open again whatever happens, so the server can drain.
        listener.Gate.Reset();
        try
        {
            var response = PostJson(client, "acked");
            await store.AppendStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await Task.Delay(100, Ct);

            Assert.False(response.IsCompleted);
            Assert.Empty(listener.Events);

            store.Release();
            Assert.Equal(HttpStatusCode.OK, (await response.WaitAsync(TimeSpan.FromSeconds(10), Ct)).StatusCode);
            Assert.Equal(["acked"], store.Committed.Select(e => e.Message));
            await listener.Notified.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(["acked"], listener.Events.Select(e => e.Message));
        }
        finally
        {
            store.Release();
            listener.Gate.Set();
        }
    }

    [Fact]
    public async Task Batch_is_committed_once_it_reaches_the_batch_size()
    {
        var store = new FakeStore();
        await using var server = Server(store, new() { ["Ingest:BatchSize"] = "3", ["Ingest:BatchDelay"] = "00:01:00" });
        var client = server.CreateClient();

        var responses = await Task.WhenAll(PostJson(client, "1"), PostJson(client, "2"), PostJson(client, "3")).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal([3], store.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task Smaller_batch_is_committed_after_the_batch_delay()
    {
        var store = new FakeStore();
        await using var server = Server(store, new() { ["Ingest:BatchSize"] = "1000", ["Ingest:BatchDelay"] = "00:00:00.300" });
        var client = server.CreateClient();

        var stopwatch = Stopwatch.StartNew();
        var response = await PostJson(client, "1", "2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(10));
        Assert.Equal([2], store.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task Failed_commit_returns_500_without_failing_other_requests_in_the_batch()
    {
        var store = new FakeStore { FailOn = "poison" };
        await using var server = Server(store, new() { ["Ingest:BatchSize"] = "4", ["Ingest:BatchDelay"] = "00:01:00" });
        var client = server.CreateClient();

        var responses = await Task.WhenAll(
            PostJson(client, "ok 1"),
            PostJson(client, "fine", "poison"),
            client.PostAsync("/ingest/clef", new StringContent("""{"@t":"2026-12-03T10:00:00Z","@m":"ok 2"}"""), Ct));

        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.InternalServerError, HttpStatusCode.Created],
            responses.Select(r => r.StatusCode));
        Assert.Equal(["ok 1", "ok 2"], store.Committed.Select(e => e.Message).Order());
    }

    [Fact]
    public async Task App_stopping_flushes_the_queue_at_once_then_refuses_new_events()
    {
        var store = new FakeStore();
        var options = Options.Create(new IngestOptions { BatchSize = 100, BatchDelay = TimeSpan.FromMinutes(1) });
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new IngestMetrics(meters.GetRequiredService<IMeterFactory>());
        var queue = new IngestQueue(options, metrics, NullLogger<IngestQueue>.Instance, TimeProvider.System);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        using var writer = new BatchWriter(
            queue, store, store, store, store, [], [], metrics, options, TimeProvider.System, lifetime, NullLogger<BatchWriter>.Instance);
        await writer.StartAsync(Ct);

        var committed = Enumerable.Range(0, 5).Select(i =>
        {
            Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Event($"e{i}")], out var task));
            return task;
        }).ToList();

        // In-flight requests are waited for before hosted services stop: the partial batch must not wait out its delay.
        lifetime.StopApplication();
        await Task.WhenAll(committed).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(EnqueueResult.Closed, queue.TryEnqueue([Event("late")], out _));
        await writer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(["e0", "e1", "e2", "e3", "e4"], store.Committed.Select(e => e.Message));
        Assert.Equal(0, queue.Depth);
    }

    [Fact]
    public async Task Spans_share_the_queue_bound_and_commit_beside_events()
    {
        var store = new FakeStore();
        var options = Options.Create(new IngestOptions { QueueCapacity = 3, BatchSize = 100, BatchDelay = TimeSpan.FromMinutes(1) });
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new IngestMetrics(meters.GetRequiredService<IMeterFactory>());
        var queue = new IngestQueue(options, metrics, NullLogger<IngestQueue>.Instance, TimeProvider.System);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        using var writer = new BatchWriter(
            queue, store, store, store, store, [], [], metrics, options, TimeProvider.System, lifetime, NullLogger<BatchWriter>.Instance);
        await writer.StartAsync(Ct);

        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Event("e")], out var events));
        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Span("s1"), Span("s2")], out var spans));
        Assert.Equal(EnqueueResult.Full, queue.TryEnqueue([Span("s3")], out _));

        lifetime.StopApplication();
        await Task.WhenAll(events, spans).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await writer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(["e"], store.Committed.Select(e => e.Message));
        Assert.Equal(["s1", "s2"], Assert.Single(store.SpanBatches).Select(s => s.Name));
        Assert.Equal(0, queue.Depth);
    }

    [Fact]
    public async Task Metric_points_share_the_queue_bound_and_commit_beside_events()
    {
        var store = new FakeStore();
        var options = Options.Create(new IngestOptions { QueueCapacity = 3, BatchSize = 100, BatchDelay = TimeSpan.FromMinutes(1) });
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new IngestMetrics(meters.GetRequiredService<IMeterFactory>());
        var queue = new IngestQueue(options, metrics, NullLogger<IngestQueue>.Instance, TimeProvider.System);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        using var writer = new BatchWriter(
            queue, store, store, store, store, [], [], metrics, options, TimeProvider.System, lifetime, NullLogger<BatchWriter>.Instance);
        await writer.StartAsync(Ct);

        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Event("e")], out var events));
        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Point("m1"), Point("m2")], out var points));
        Assert.Equal(EnqueueResult.Full, queue.TryEnqueue([Point("m3")], out _));

        lifetime.StopApplication();
        await Task.WhenAll(events, points).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await writer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(["e"], store.Committed.Select(e => e.Message));
        Assert.Equal(["m1", "m2"], Assert.Single(store.MetricBatches).Select(p => p.Name));
        Assert.Equal(0, queue.Depth);
    }

    [Fact]
    public async Task A_record_whose_fingerprint_throws_is_stored_without_a_group_and_counted()
    {
        var store = new FakeStore();
        var options = Options.Create(new IngestOptions { BatchSize = 100, BatchDelay = TimeSpan.FromMinutes(1) });
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var scope = meters.GetRequiredService<IMeterFactory>();
        var failed = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == scope && instrument.Name == "telltail.ingest.fingerprint.failed")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                failed.AddOrUpdate((string)tag.Value!, value, (_, total) => total + value);
            }
        });
        listener.Start();

        var metrics = new IngestMetrics(scope);
        var queue = new IngestQueue(options, metrics, NullLogger<IngestQueue>.Instance, TimeProvider.System);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        using var writer = new BatchWriter(
            queue, store, store, store, store, [], [], metrics, options, TimeProvider.System, lifetime, NullLogger<BatchWriter>.Instance);
        await writer.StartAsync(Ct);

        // Reading the exception's attributes (or the span's events) throws: a fingerprinting bug must not fail the request.
        const string stale = "0123456789abcdef";
        var bad = Event("bad") with { Exception = "System.Exception: boom", Attributes = new ThrowingAttributes(), ErrorGroup = stale };
        var badSpan = Span("bad span") with { Status = SpanStatuses.Error, Events = new ThrowingEvents(), ErrorGroup = stale };
        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Event("ok"), bad], out var events));
        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([badSpan], out var spans));

        lifetime.StopApplication();
        await Task.WhenAll(events, spans).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await writer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(["ok", "bad"], store.Committed.Select(e => e.Message));
        Assert.All(store.Committed, e => Assert.Null(e.ErrorGroup));
        Assert.Null(Assert.Single(Assert.Single(store.SpanBatches)).ErrorGroup);
        Assert.Equal(1, failed.GetValueOrDefault("logs"));
        Assert.Equal(1, failed.GetValueOrDefault("traces"));
    }

    [Fact]
    public async Task Profile_samples_share_the_queue_bound_and_commit_beside_events()
    {
        var store = new FakeStore();
        var options = Options.Create(new IngestOptions { QueueCapacity = 3, BatchSize = 100, BatchDelay = TimeSpan.FromMinutes(1) });
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new IngestMetrics(meters.GetRequiredService<IMeterFactory>());
        var queue = new IngestQueue(options, metrics, NullLogger<IngestQueue>.Instance, TimeProvider.System);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        using var writer = new BatchWriter(
            queue, store, store, store, store, [], [], metrics, options, TimeProvider.System, lifetime, NullLogger<BatchWriter>.Instance);
        await writer.StartAsync(Ct);

        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Event("e")], out var events));
        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Sample("p1"), Sample("p2")], out var samples));
        Assert.Equal(EnqueueResult.Full, queue.TryEnqueue([Sample("p3")], out _));

        lifetime.StopApplication();
        await Task.WhenAll(events, samples).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await writer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(["e"], store.Committed.Select(e => e.Message));
        Assert.Equal(["p1", "p2"], Assert.Single(store.ProfileBatches).Select(p => p.Stack[0]));
        Assert.Equal(0, queue.Depth);
    }

    [Fact]
    public async Task An_event_whose_pattern_throws_is_stored_without_one_and_counted()
    {
        var store = new FakeStore();
        var options = Options.Create(new IngestOptions { BatchSize = 100, BatchDelay = TimeSpan.FromMinutes(1) });
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var scope = meters.GetRequiredService<IMeterFactory>();
        long failed = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == scope && instrument.Name == "telltail.ingest.pattern.failed")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref failed, value));
        listener.Start();

        var metrics = new IngestMetrics(scope);
        var queue = new IngestQueue(options, metrics, NullLogger<IngestQueue>.Instance, TimeProvider.System);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        using var writer = new BatchWriter(
            queue, store, store, store, store, [], [], metrics, options, TimeProvider.System, lifetime, NullLogger<BatchWriter>.Instance);
        await writer.StartAsync(Ct);

        // A message the pattern can't be worked out from (here none at all): a bug there must not fail the request.
        var bad = Event("bad") with { Message = null!, Pattern = "0123456789abcdef" };
        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue([Event("ok"), bad], out var events));

        lifetime.StopApplication();
        await events.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await writer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(
            [EventPatterns.Of("ok", "ok").Key, null],
            store.Committed.Select(e => e.Pattern));
        Assert.Equal(1, Interlocked.Read(ref failed));
        Assert.Equal(0, queue.Depth);
    }

    [Fact]
    public async Task Throughput_and_queue_depth_are_published_as_metrics()
    {
        var store = new FakeStore { Blocked = true };
        await using var server = Server(store, []);
        var client = server.CreateClient();
        var scope = server.Services.GetRequiredService<IMeterFactory>();

        var values = new ConcurrentDictionary<string, long>();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == IngestMetrics.MeterName && instrument.Meter.Scope == scope)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            values.AddOrUpdate(instrument.Name, value, (_, total) => instrument is ObservableGauge<long> ? value : total + value);
            if (instrument.Name == "telltail.ingest.records.committed")
            {
                committed.TrySetResult();
            }
        });
        listener.Start();

        var response = PostJson(client, "a", "b", "c");
        await store.AppendStarted.Task.WaitAsync(Ct);
        listener.RecordObservableInstruments();
        Assert.Equal(3, values["telltail.ingest.queue.depth"]);

        store.Release();
        await response;
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        listener.RecordObservableInstruments();
        Assert.Equal(0, values["telltail.ingest.queue.depth"]);
        Assert.Equal(3, values["telltail.ingest.records.committed"]);
    }

    private static TellTailFactory Server(
        FakeStore store, Dictionary<string, string> settings, Action<IServiceCollection>? services = null) =>
        TellTailFactory.With(settings, s =>
        {
            s.AddSingleton<IEventStore>(store);
            s.AddSingleton<ISpanStore>(store);
            s.AddSingleton<IMetricStore>(store);
            s.AddSingleton<IProfileStore>(store);
            services?.Invoke(s);
        });

    private static Task<HttpResponseMessage> PostJson(HttpClient client, params string[] messages) =>
        client.PostAsync(
            "/api/ingest/json",
            new StringContent($"[{string.Join(",", messages.Select(m => $$"""{"message":"{{m}}"}"""))}]", Encoding.UTF8, "application/json"),
            Ct);

    private static LogEvent Event(string message) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        IngestedAt = DateTimeOffset.UtcNow,
        Id = Guid.CreateVersion7(),
        Level = "Information",
        MessageTemplate = message,
        Message = message,
        TemplateHash = 0,
    };

    private static MetricPoint Point(string name) => new()
    {
        Name = name,
        Type = TellTail.Query.MetricType.Gauge,
        Timestamp = DateTimeOffset.UtcNow,
        Value = 1,
        IngestedAt = DateTimeOffset.UtcNow,
    };

    private static ProfileSample Sample(string frame) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EndTime = DateTimeOffset.UtcNow,
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = [frame],
        Value = 1,
        ProfileId = "p",
        IngestedAt = DateTimeOffset.UtcNow,
    };

    private static Span Span(string name) => new()
    {
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        SpanId = "00f067aa0ba902b7",
        Name = name,
        Kind = SpanKinds.Internal,
        Start = DateTimeOffset.UtcNow,
        DurationNs = 0,
        Status = SpanStatuses.Unset,
        IngestedAt = DateTimeOffset.UtcNow,
    };

    // Attributes whose every read throws, as a fingerprinting bug would.
    private sealed class ThrowingAttributes : IReadOnlyDictionary<string, System.Text.Json.JsonElement>
    {
        public System.Text.Json.JsonElement this[string key] => throw new InvalidOperationException("read");

        public IEnumerable<string> Keys => throw new InvalidOperationException("read");

        public IEnumerable<System.Text.Json.JsonElement> Values => throw new InvalidOperationException("read");

        public int Count => 0;

        public bool ContainsKey(string key) => throw new InvalidOperationException("read");

        public bool TryGetValue(string key, out System.Text.Json.JsonElement value) => throw new InvalidOperationException("read");

        public IEnumerator<KeyValuePair<string, System.Text.Json.JsonElement>> GetEnumerator() => throw new InvalidOperationException("read");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Span events whose every read throws.
    private sealed class ThrowingEvents : IReadOnlyList<SpanEvent>
    {
        public SpanEvent this[int index] => throw new InvalidOperationException("read");

        public int Count => throw new InvalidOperationException("read");

        public IEnumerator<SpanEvent> GetEnumerator() => throw new InvalidOperationException("read");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class FakeStore : IEventStore, ISpanStore, IMetricStore, IProfileStore
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Blocked { get; init; }

        public string? FailOn { get; init; }

        public TaskCompletionSource AppendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<IReadOnlyList<LogEvent>> Batches { get; } = new();

        public IEnumerable<LogEvent> Committed => Batches.SelectMany(b => b);

        public ConcurrentQueue<IReadOnlyList<Span>> SpanBatches { get; } = new();

        public ConcurrentQueue<IReadOnlyList<MetricPoint>> MetricBatches { get; } = new();

        public ConcurrentQueue<IReadOnlyList<ProfileSample>> ProfileBatches { get; } = new();

        public Task AppendAsync(IReadOnlyList<ProfileSample> samples, CancellationToken cancellationToken = default)
        {
            ProfileBatches.Enqueue([.. samples]);
            return Task.CompletedTask;
        }

        public Task AppendAsync(IReadOnlyList<MetricPoint> points, CancellationToken cancellationToken = default)
        {
            MetricBatches.Enqueue([.. points]);
            return Task.CompletedTask;
        }

        public Task AppendAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default)
        {
            SpanBatches.Enqueue([.. spans]);
            return Task.CompletedTask;
        }

        public void Release() => _gate.TrySetResult();

        public async Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default)
        {
            AppendStarted.TrySetResult();
            if (Blocked)
            {
                await _gate.Task;
            }

            if (FailOn is not null && events.Any(e => e.Message == FailOn))
            {
                throw new IOException("disk on fire");
            }

            Batches.Enqueue([.. events]);
        }

        public Task<RetentionResult> ApplyRetentionAsync(
            RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(RetentionResult.Nothing);
    }

    private sealed class Listener : ICommittedEventsListener
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public TaskCompletionSource Notified { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Holds the writer in <see cref="OnCommitted"/> (after it is noted) while reset.</summary>
        public ManualResetEventSlim Gate { get; } = new(initialState: true);

        public void OnCommitted(IReadOnlyList<LogEvent> events)
        {
            foreach (var e in events)
            {
                Events.Enqueue(e);
            }

            Notified.TrySetResult();
            Gate.Wait();
        }
    }
}
