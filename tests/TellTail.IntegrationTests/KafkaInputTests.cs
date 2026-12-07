using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using Testcontainers.Redpanda;
using TellTail.Core.Events;
using TellTail.Ingest.Otlp;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// The Kafka consumer's batching, offset commits and failure handling (<see cref="KafkaConsumer"/>) against a fake client
/// and sink: no broker.
/// </summary>
public sealed class KafkaConsumerTests
{
    private static readonly TopicPartition P0 = new("logs", 0);
    private static readonly TopicPartition P1 = new("logs", 1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Offsets_are_committed_only_once_the_batch_is_stored()
    {
        var client = new FakeKafkaClient(P0, P1);
        client.Write(P0, Clef("a"), Clef("b"), Clef("c"));
        client.Write(P1, Clef("d"), Clef("e"));
        var sink = new FakeSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var options = Options(maxBatchMessages: 5);
        options.ApiKey = "tt_key";
        options.Properties["site"] = "dc1";

        await using var run = Run(options, client, sink);
        await Until(() => sink.Calls == 1);
        await Task.Delay(100, Ct);
        Assert.Empty(client.Commits);

        sink.Gate.SetResult();
        await Until(() => client.Commits.Count == 1);
        Assert.Equal([new TopicPartitionOffset(P0, 3), new TopicPartitionOffset(P1, 2)], client.Commits[0].OrderBy(o => o.Partition.Value));
        Assert.Equal(["a", "b", "c", "d", "e"], sink.Stored.Select(e => e.Message).Order());
        Assert.All(sink.Stored, e => Assert.Equal("dc1", e.Attributes["site"].GetString()));
        Assert.Equal(["tt_key"], sink.ApiKeys.Distinct());
        Assert.Null(run.Status.LastError);
        Assert.NotNull(run.Status.LastSuccessAt);
    }

    [Fact]
    public async Task A_batch_that_is_not_stored_is_not_committed_and_is_read_again()
    {
        var client = new FakeKafkaClient(P0);
        client.Write(P0, Clef("a"), Clef("b"));
        var sink = new FakeSink { Failures = 1 };

        await using var run = Run(Options(maxBatchMessages: 2), client, sink);
        await Until(() => client.Commits.Count == 1);

        Assert.Equal([new TopicPartitionOffset(P0, 0)], client.Seeks);
        Assert.Equal(2, sink.Calls);
        Assert.Equal(["a", "b"], sink.Stored.Select(e => e.Message));
        Assert.Equal([new TopicPartitionOffset(P0, 2)], client.Commits[0]);
    }

    [Fact]
    public async Task Messages_that_cant_be_read_are_skipped_and_committed()
    {
        var client = new FakeKafkaClient(P0);
        client.Write(P0, Clef("a"), Encoding.UTF8.GetBytes("not json"), null, Encoding.UTF8.GetBytes(new string(' ', 100) + "{\"@t\":\"2026-12-07T10:00:00Z\",\"@m\":\"big\"}"), Clef("b"));
        var sink = new FakeSink();
        var options = Options(maxBatchMessages: 5);
        options.MaxMessageBytes = 100;

        await using var run = Run(options, client, sink);
        await Until(() => client.Commits.Count == 1);

        Assert.Equal(["a", "b"], sink.Stored.Select(e => e.Message));
        Assert.Equal([new TopicPartitionOffset(P0, 5)], client.Commits[0]);
    }

    [Fact]
    public async Task Messages_of_a_partition_revoked_before_they_are_stored_are_left_to_its_next_owner()
    {
        var client = new FakeKafkaClient(P0, P1);
        client.Write(P0, Clef("a"), Clef("b"));
        client.Write(P1, Clef("c"), Clef("d"));
        client.RevokeAfter(4, P1);
        var sink = new FakeSink();
        var options = Options(maxBatchMessages: 100);
        options.MaxBatchDelay = TimeSpan.FromMilliseconds(200);

        await using var run = Run(options, client, sink);
        await Until(() => client.Commits.Count == 1);

        Assert.Equal(["a", "b"], sink.Stored.Select(e => e.Message));
        Assert.Equal([new TopicPartitionOffset(P0, 2)], client.Commits[0]);
    }

    [Fact]
    public async Task While_a_batch_is_being_stored_the_partitions_are_paused_and_polled_then_resumed()
    {
        // The queue full, or a slow store waiting for the batch's commit: either way the store takes a while.
        var client = new FakeKafkaClient(P0);
        client.Write(P0, Clef("a"));
        var sink = new FakeSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };

        await using var run = Run(Options(maxBatchMessages: 1), client, sink, pauseAfter: TimeSpan.FromMilliseconds(50));
        await Until(() => client.PausedCalls.Count == 1);
        var polls = client.Polls;
        await Until(() => client.Polls >= polls + 3);

        // Assigned meanwhile: its message is put back and the partition paused too, until the batch is stored.
        client.Write(P1, Clef("b"));
        client.Assign(P1);
        await Until(() => client.PausedCalls.SelectMany(p => p).Contains(P1));
        Assert.Empty(client.Commits);

        sink.Gate.SetResult();
        await Until(() => client.Commits.Count == 2);
        Assert.Equal([P0, P1], client.ResumedCalls.SelectMany(p => p).Order(Comparer));
        Assert.Equal([new TopicPartitionOffset(P0, 1)], client.Commits[0]);
        Assert.Equal([new TopicPartitionOffset(P1, 1)], client.Commits[1]);
        Assert.Equal(["a", "b"], sink.Stored.Select(e => e.Message));
        Assert.False(client.PolledOnPoolThread, "Consume ran on a thread pool thread");
    }

    [Fact]
    public async Task A_store_done_quickly_neither_pauses_nor_polls()
    {
        var client = new FakeKafkaClient(P0);
        client.Write(P0, Clef("a"), Clef("b"));
        var sink = new FakeSink();

        await using var run = Run(Options(maxBatchMessages: 1), client, sink);
        await Until(() => client.Commits.Count == 2);
        Assert.Empty(client.PausedCalls);
    }

    [Fact]
    public async Task The_backlog_is_worked_out_at_most_once_a_second_not_per_message()
    {
        var client = new FakeKafkaClient(P0);
        client.Write(P0, [.. Enumerable.Range(0, 2000).Select(i => Clef($"m{i}"))]);
        var sink = new FakeSink();
        var started = DateTime.UtcNow;

        await using var run = Run(Options(maxBatchMessages: 100), client, sink);
        await Until(() => client.Commits.Count == 20);
        await Until(() => run.Status.Backlog == 0);
        var seconds = (DateTime.UtcNow - started).TotalSeconds;
        Assert.InRange(client.LagCalls, 1, (int)Math.Ceiling(seconds / KafkaConsumer.LagInterval.TotalSeconds) + 2);
    }

    [Fact]
    public async Task The_consumer_runs_on_a_thread_of_its_own_not_the_pools()
    {
        var client = new FakeKafkaClient(P0);
        client.Write(P0, Clef("a"), Clef("b"), Clef("c"));
        var sink = new FakeSink { Yield = true };
        using var meter = new Meter("test");
        var consumer = new KafkaConsumer(
            Options(maxBatchMessages: 1), new FakeFactory(client), sink, new KafkaInputMetrics(meter), new InputStatus("kafka", "orders"), "telltail-test",
            TimeProvider.System, NullLogger<KafkaConsumer>.Instance);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var running = consumer.Start(stop.Token);
        await Until(() => client.Commits.Count == 3);
        await stop.CancelAsync();
        await running;

        Assert.True(client.Polls > 3);
        Assert.False(client.PolledOnPoolThread, "Consume ran on a thread pool thread");
        Assert.False(sink.StoredOnConsumingThread, "the store's continuations ran on the consuming thread");
    }

    [Fact]
    public async Task Stopping_waits_for_the_batch_being_stored_commits_it_and_leaves_the_group()
    {
        var client = new FakeKafkaClient(P0);
        client.Write(P0, Clef("a"));
        var sink = new FakeSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var meter = new Meter("test");
        var consumer = new KafkaConsumer(
            Options(maxBatchMessages: 1), new FakeFactory(client), sink, new KafkaInputMetrics(meter), new InputStatus("kafka", "orders"), "telltail-test",
            TimeProvider.System, NullLogger<KafkaConsumer>.Instance);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var running = consumer.Start(stop.Token);
        await Until(() => sink.Calls == 1);
        await stop.CancelAsync();
        await Task.Delay(200, Ct);
        Assert.False(running.IsCompleted);
        Assert.False(client.Closed);

        sink.Gate.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal([new TopicPartitionOffset(P0, 1)], Assert.Single(client.Commits));
        Assert.True(client.Closed);
        Assert.Equal(["a"], sink.Stored.Select(e => e.Message));
    }

    [Fact]
    public async Task Stopping_gives_up_a_batch_not_stored_within_the_drain_timeout()
    {
        var client = new FakeKafkaClient(P0);
        client.Write(P0, Clef("a"));
        var sink = new FakeSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var meter = new Meter("test");
        var consumer = new KafkaConsumer(
            Options(maxBatchMessages: 1), new FakeFactory(client), sink, new KafkaInputMetrics(meter), new InputStatus("kafka", "orders"), "telltail-test",
            TimeProvider.System, NullLogger<KafkaConsumer>.Instance)
        {
            DrainTimeout = TimeSpan.FromMilliseconds(300),
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var running = consumer.Start(stop.Token);
        await Until(() => sink.Calls == 1);
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Empty(client.Commits);
        Assert.True(client.Closed);
        Assert.Empty(sink.Stored);
    }

    [Fact]
    public async Task An_error_is_cleared_a_minute_on_when_no_partition_is_assigned_and_nothing_failed_since()
    {
        var client = new FakeKafkaClient();
        var sink = new FakeSink();

        await using var run = Run(Options(maxBatchMessages: 1), client, sink);
        run.Status.Failed(DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30), "Broker: Coordinator not available");
        await Task.Delay(300, Ct);
        Assert.NotNull(run.Status.LastError);

        run.Status.Failed(DateTimeOffset.UtcNow - KafkaConsumer.RecoveredAfter - TimeSpan.FromSeconds(1), "Broker: Coordinator not available");
        await Until(() => run.Status.LastError is null);
        Assert.Empty(client.Assignment);
    }

    [Fact]
    public async Task Revoked_partitions_are_no_longer_resumed()
    {
        var client = new FakeKafkaClient(P0, P1);
        client.Write(P0, Clef("a"));
        var sink = new FakeSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };

        await using var run = Run(Options(maxBatchMessages: 1), client, sink, pauseAfter: TimeSpan.FromMilliseconds(50));
        await Until(() => client.PausedCalls.SelectMany(p => p).Distinct().Count() == 2);
        client.Revoke(P1);
        await Until(() => client.Polls > 0 && client.Assignment.Count == 1);
        await Task.Delay(100, Ct);

        sink.Gate.SetResult();
        await Until(() => client.Commits.Count == 1);
        Assert.Equal([P0], client.ResumedCalls.SelectMany(p => p));
    }

    [Fact]
    public async Task A_failed_commit_is_counted_and_the_consumer_goes_on()
    {
        var client = new FakeKafkaClient(P0) { FailCommits = 1 };
        client.Write(P0, Clef("a"));
        var sink = new FakeSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var run = Run(Options(maxBatchMessages: 1), client, sink);
        var counted = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == run.Meter)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => counted.AddOrUpdate(instrument.Name, value, (_, total) => total + value));
        listener.Start();
        sink.Gate.SetResult();

        await Until(() => run.Status.LastError is not null);
        Assert.Contains("Committing offsets failed", run.Status.LastError, StringComparison.Ordinal);

        // Stored though not committed: counted as consumed and stored.
        Assert.Equal(1, counted.GetValueOrDefault("telltail.ingest.kafka.messages.consumed"));
        Assert.Equal(1, counted.GetValueOrDefault("telltail.ingest.kafka.events"));
        Assert.Equal(1, counted.GetValueOrDefault("telltail.ingest.kafka.failures"));

        client.Write(P0, Clef("b"));
        await Until(() => client.Commits.Count == 1);
        Assert.Equal([new TopicPartitionOffset(P0, 2)], client.Commits[0]);
        Assert.Null(run.Status.LastError);
    }

    [Fact]
    public async Task A_fatal_client_error_starts_a_new_client()
    {
        var first = new FakeKafkaClient(P0) { FatalOnConsume = "broker fenced this member" };
        var second = new FakeKafkaClient(P0);
        second.Write(P0, Clef("a"));
        var factory = new FakeFactory(first, second);
        var sink = new FakeSink();
        var status = new InputStatus("kafka", "orders");
        using var meter = new Meter("test");
        var consumer = new KafkaConsumer(
            Options(maxBatchMessages: 1), factory, sink, new KafkaInputMetrics(meter), status, "telltail-test", TimeProvider.System, NullLogger<KafkaConsumer>.Instance);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var running = consumer.Start(stop.Token);
        await Until(() => second.Commits.Count == 1, TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await running;

        Assert.True(first.Closed);
        Assert.True(second.Closed);
        Assert.Equal(["logs"], first.Subscribed);
        Assert.Equal(["a"], sink.Stored.Select(e => e.Message));
    }

    private static readonly Comparer<TopicPartition> Comparer = Comparer<TopicPartition>.Create((a, b) => a.Partition.Value.CompareTo(b.Partition.Value));

    private static KafkaConsumerOptions Options(int maxBatchMessages) => new()
    {
        Name = "orders",
        BootstrapServers = "kafka:9092",
        Topics = "logs",
        Format = InputFormat.Clef,
        MaxBatchMessages = maxBatchMessages,
        MaxBatchDelay = TimeSpan.FromSeconds(30),
    };

    private static byte[] Clef(string message) => Encoding.UTF8.GetBytes($"{{\"@t\":\"2026-12-07T10:00:00Z\",\"@m\":\"{message}\"}}");

    private static Running Run(KafkaConsumerOptions options, FakeKafkaClient client, FakeSink sink, TimeSpan? pauseAfter = null)
    {
        var meter = new Meter("test");
        var status = new InputStatus("kafka", options.Name!);
        var consumer = new KafkaConsumer(
            options, new FakeFactory(client), sink, new KafkaInputMetrics(meter), status, "telltail-test", TimeProvider.System, NullLogger<KafkaConsumer>.Instance)
        {
            PauseAfter = pauseAfter ?? TimeSpan.FromSeconds(1),
        };
        var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        return new Running(KafkaConsumer.OnOwnThread("test-consumer", () => consumer.Consume(client, stop.Token)), stop, status, meter);
    }

    private static async Task Until(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(10, Ct);
        }
    }

    private sealed class Running(Task consuming, CancellationTokenSource stop, InputStatus status, Meter meter) : IAsyncDisposable
    {
        public InputStatus Status { get; } = status;

        public Meter Meter { get; } = meter;

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consuming);
            stop.Dispose();
            Meter.Dispose();
        }
    }

    /// <summary>Partitions as lists of messages with a read position each; seeks move it, commits are recorded.</summary>
    internal sealed class FakeKafkaClient(params TopicPartition[] assigned) : IKafkaClient
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<TopicPartition, List<byte[]?>> _log = [];
        private readonly Dictionary<TopicPartition, long> _position = [];
        private readonly List<TopicPartition> _assigned = [.. assigned];
        private readonly HashSet<TopicPartition> _paused = [];
        private readonly List<TopicPartition> _revoked = [];
        private (int After, TopicPartition Partition)? _revoke;
        private int _consumed;

        private readonly List<IReadOnlyList<TopicPartitionOffset>> _commits = [];
        private readonly List<TopicPartitionOffset> _seeks = [];
        private readonly List<IReadOnlyList<TopicPartition>> _pausedCalls = [];
        private readonly List<IReadOnlyList<TopicPartition>> _resumedCalls = [];

        // Copies: the consumer adds to them on its own thread.
        public List<IReadOnlyList<TopicPartitionOffset>> Commits => Snapshot(_commits);

        public List<TopicPartitionOffset> Seeks => Snapshot(_seeks);

        public List<IReadOnlyList<TopicPartition>> PausedCalls => Snapshot(_pausedCalls);

        public List<IReadOnlyList<TopicPartition>> ResumedCalls => Snapshot(_resumedCalls);

        public IReadOnlyList<string> Subscribed { get; private set; } = [];

        public int Polls { get; private set; }

        /// <summary>Whether <see cref="Consume"/> was ever called on a thread pool thread.</summary>
        public bool PolledOnPoolThread { get; private set; }

        public int FailCommits { get; set; }

        public string? FatalOnConsume { get; init; }

        public Action<string, bool>? OnError { get; set; }

        public bool Closed { get; private set; }

        public IReadOnlyList<TopicPartition> Assignment
        {
            get
            {
                lock (_lock)
                {
                    return [.. _assigned];
                }
            }
        }

        public void Write(TopicPartition partition, params byte[]?[] values)
        {
            lock (_lock)
            {
                if (!_log.TryGetValue(partition, out var log))
                {
                    _log[partition] = log = [];
                    _position[partition] = 0;
                }

                log.AddRange(values);
            }
        }

        /// <summary>Revokes <paramref name="partition"/> in the poll after <paramref name="after"/> messages were read.</summary>
        public void RevokeAfter(int after, TopicPartition partition) => _revoke = (after, partition);

        /// <summary>Revokes <paramref name="partition"/> in the next poll.</summary>
        public void Revoke(TopicPartition partition) => _revoke = (0, partition);

        /// <summary>Assigns <paramref name="partition"/> too (as a rebalance in a poll would).</summary>
        public void Assign(TopicPartition partition)
        {
            lock (_lock)
            {
                _assigned.Add(partition);
            }
        }

        public void Subscribe(IReadOnlyList<string> topics) => Subscribed = topics;

        public KafkaRecord? Consume(TimeSpan timeout)
        {
            if (FatalOnConsume is { } fatal)
            {
                OnError?.Invoke(fatal, true);
                return null;
            }

            lock (_lock)
            {
                Polls++;
                PolledOnPoolThread |= Thread.CurrentThread.IsThreadPoolThread;
                if (_revoke is { } revoke && _consumed >= revoke.After)
                {
                    _revoke = null;
                    _assigned.Remove(revoke.Partition);
                    _paused.Remove(revoke.Partition);
                    _revoked.Add(revoke.Partition);
                }

                foreach (var partition in _assigned.Where(p => !_paused.Contains(p)))
                {
                    if (_log.TryGetValue(partition, out var log) && _position[partition] < log.Count)
                    {
                        var offset = _position[partition]++;
                        _consumed++;
                        return new KafkaRecord(partition, offset, log[(int)offset]);
                    }
                }
            }

            Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(5, timeout.TotalMilliseconds)));
            return null;
        }

        public IReadOnlyList<TopicPartition> TakeRevoked()
        {
            lock (_lock)
            {
                var revoked = _revoked.ToList();
                _revoked.Clear();
                return revoked;
            }
        }

        public void Commit(IReadOnlyList<TopicPartitionOffset> offsets)
        {
            lock (_lock)
            {
                if (FailCommits > 0)
                {
                    FailCommits--;
                    throw new KafkaException(ErrorCode.RebalanceInProgress);
                }

                _commits.Add(offsets);
            }
        }

        public void Seek(TopicPartitionOffset offset)
        {
            lock (_lock)
            {
                _seeks.Add(offset);
                _position[offset.TopicPartition] = offset.Offset.Value;
            }
        }

        public void Pause(IReadOnlyList<TopicPartition> partitions)
        {
            lock (_lock)
            {
                _pausedCalls.Add([.. partitions]);
                _paused.UnionWith(partitions);
            }
        }

        public void Resume(IReadOnlyList<TopicPartition> partitions)
        {
            lock (_lock)
            {
                _resumedCalls.Add([.. partitions]);
                _paused.ExceptWith(partitions);
            }
        }

        public int LagCalls { get; private set; }

        public long? Lag()
        {
            lock (_lock)
            {
                LagCalls++;
                return _assigned.Sum(p => _log.TryGetValue(p, out var log) ? log.Count - _position[p] : 0);
            }
        }

        public void Close() => Closed = true;

        private List<T> Snapshot<T>(List<T> list)
        {
            lock (_lock)
            {
                return [.. list];
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeFactory(params FakeKafkaClient[] clients) : IKafkaClientFactory
    {
        private int _next;

        public IKafkaClient Create(KafkaConsumerOptions options, string clientId, Action<string, bool> onError)
        {
            var client = clients[Math.Min(_next++, clients.Length - 1)];
            client.OnError = onError;
            return client;
        }
    }

    /// <summary>Records what it stores; can hold a store (<see cref="Gate"/>), fail it, or finish it on another thread (<see cref="Yield"/>).</summary>
    internal sealed class FakeSink : IInputSink
    {
        private readonly Lock _lock = new();

        public List<LogEvent> Stored { get; } = [];

        public List<string?> ApiKeys { get; } = [];

        public int Calls;

        public TaskCompletionSource? Gate { get; init; }

        public int Failures { get; set; }

        /// <summary>Completes each store after a moment, on a thread pool thread (as the batch writer's commit does).</summary>
        public bool Yield { get; init; }

        /// <summary>Whether a store's continuation after its <see cref="Yield"/> ran on the thread that called it.</summary>
        public bool StoredOnConsumingThread { get; private set; }

        public async Task StoreAsync(IReadOnlyList<LogEvent> events, string? apiKey, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Yield)
            {
                var caller = Environment.CurrentManagedThreadId;
                await Task.Delay(20, cancellationToken);
                StoredOnConsumingThread |= Environment.CurrentManagedThreadId == caller;
            }

            if (Gate is not null)
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }

            if (Failures > 0)
            {
                Failures--;
                throw new InvalidOperationException("The store is down.");
            }

            lock (_lock)
            {
                Stored.AddRange(events);
                ApiKeys.Add(apiKey);
            }
        }
    }
}

/// <summary>
/// The Kafka consumers of a real server against a Redpanda broker (the Kafka protocol): CLEF and OTLP messages are
/// stored and their offsets committed; two nodes in one group split the partitions. Skipped without Docker.
/// </summary>
public sealed class KafkaIngestTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<TellTailFactory> _servers = [];
    private RedpandaContainer? _broker;

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        if (_broker is not null)
        {
            await _broker.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Clef_and_otlp_messages_are_stored_and_their_offsets_committed()
    {
        var brokers = await StartBrokerAsync();
        await CreateTopicAsync(brokers, "clef-logs", partitions: 2);
        await CreateTopicAsync(brokers, "otlp-logs", partitions: 1);
        var run = Guid.NewGuid().ToString("N");
        var server = Server(new()
        {
            ["Ingest:Kafka:Consumers:0:Name"] = "clef",
            ["Ingest:Kafka:Consumers:0:BootstrapServers"] = brokers,
            ["Ingest:Kafka:Consumers:0:Topics"] = "clef-logs",
            ["Ingest:Kafka:Consumers:0:Format"] = "Clef",
            ["Ingest:Kafka:Consumers:0:StartOffset"] = "Earliest",
            ["Ingest:Kafka:Consumers:0:MaxBatchDelay"] = "00:00:00.100",
            ["Ingest:Kafka:Consumers:0:Properties:source"] = "kafka",
            ["Ingest:Kafka:Consumers:1:Name"] = "otlp",
            ["Ingest:Kafka:Consumers:1:BootstrapServers"] = brokers,
            ["Ingest:Kafka:Consumers:1:Topics"] = "otlp-logs",
            ["Ingest:Kafka:Consumers:1:Format"] = "OtlpProtobuf",
            ["Ingest:Kafka:Consumers:1:StartOffset"] = "Earliest",
            ["Ingest:Kafka:Consumers:1:MaxBatchDelay"] = "00:00:00.100",
        });

        using (var producer = new ProducerBuilder<Null, byte[]>(new ProducerConfig { BootstrapServers = brokers, Acks = Acks.All }).Build())
        {
            for (var i = 0; i < 10; i++)
            {
                var value = $"{{\"@t\":\"2026-12-07T10:00:00Z\",\"@mt\":\"clef {{N}} {run}\",\"N\":{i}}}\n";
                await producer.ProduceAsync(new TopicPartition("clef-logs", i % 2), new Message<Null, byte[]> { Value = Encoding.UTF8.GetBytes(value) }, Ct);
            }

            await producer.ProduceAsync("clef-logs", new Message<Null, byte[]> { Value = "not json"u8.ToArray() }, Ct);
            await producer.ProduceAsync("otlp-logs", new Message<Null, byte[]> { Value = OtlpRequest($"otlp one {run}", $"otlp two {run}") }, Ct);
        }

        var events = await WaitForEventsAsync(server, run, 12);
        Assert.Equal(12, events.Count);
        Assert.Equal(10, events.Count(e => e.Attributes.TryGetValue("source", out var s) && s.GetString() == "kafka"));
        Assert.Contains(events, e => e.Message == $"otlp two {run}" && e.Service == "checkout");

        // Committed, each consumer in its own group (telltail-<Name>): the bad message too (it never holds up its partition).
        await WaitForCommittedAsync(brokers, "telltail-clef", ("clef-logs", 11));
        await WaitForCommittedAsync(brokers, "telltail-otlp", ("otlp-logs", 1));
    }

    [Fact]
    public async Task Two_nodes_in_one_group_split_the_partitions_and_store_each_message_once()
    {
        var brokers = await StartBrokerAsync();
        await CreateTopicAsync(brokers, "shared-logs", partitions: 2);
        var run = Guid.NewGuid().ToString("N");
        Dictionary<string, string> settings = new()
        {
            ["Ingest:Kafka:Consumers:0:Name"] = "shared",
            ["Ingest:Kafka:Consumers:0:BootstrapServers"] = brokers,
            ["Ingest:Kafka:Consumers:0:Topics"] = "shared-logs",
            ["Ingest:Kafka:Consumers:0:Format"] = "Json",
            ["Ingest:Kafka:Consumers:0:StartOffset"] = "Earliest",
            ["Ingest:Kafka:Consumers:0:MaxBatchDelay"] = "00:00:00.100",
        };
        var first = Server(settings);
        var second = Server(settings);

        // Both members have a partition before anything is written.
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = brokers }).Build();
        await Until(async () =>
        {
            var group = (await admin.DescribeConsumerGroupsAsync(["telltail-shared"])).ConsumerGroupDescriptions.Single();
            return group.State == ConsumerGroupState.Stable && group.Members.Count == 2 && group.Members.All(m => m.Assignment.TopicPartitions.Count == 1);
        });

        using (var producer = new ProducerBuilder<Null, byte[]>(new ProducerConfig { BootstrapServers = brokers, Acks = Acks.All }).Build())
        {
            for (var i = 0; i < 20; i++)
            {
                await producer.ProduceAsync(
                    new TopicPartition("shared-logs", i % 2), new Message<Null, byte[]> { Value = Encoding.UTF8.GetBytes($"{{\"message\":\"shared {i} {run}\"}}") }, Ct);
            }
        }

        await WaitForCommittedAsync(brokers, "telltail-shared", ("shared-logs", 20));
        var onFirst = await WaitForEventsAsync(first, run, 10);
        var onSecond = await WaitForEventsAsync(second, run, 10);
        Assert.Equal(10, onFirst.Count);
        Assert.Equal(10, onSecond.Count);
        Assert.Equal(20, onFirst.Concat(onSecond).Select(e => e.Message).Distinct().Count());
    }

    private TellTailFactory Server(Dictionary<string, string> settings)
    {
        var server = TellTailFactory.With(settings);
        _servers.Add(server);
        server.CreateAuthenticatedClient();
        return server;
    }

    /// <summary>Starts Redpanda (skipping the test without Docker) and returns its bootstrap address.</summary>
    private async Task<string> StartBrokerAsync()
    {
        try
        {
            _broker = new RedpandaBuilder("docker.redpanda.com/redpandadata/redpanda:v22.2.1").Build();
            await _broker.StartAsync(Ct);
        }
        catch (DockerUnavailableException)
        {
            Assert.Skip("Docker is not available.");
        }

        return _broker.GetBootstrapAddress().Replace("PLAINTEXT://", "", StringComparison.Ordinal);
    }

    /// <summary>
    /// Creates the topic, retrying while the broker isn't ready yet (its "started" log line comes before it takes every
    /// request), and waits until each partition has a leader: then producing and consuming work at once.
    /// </summary>
    private static async Task CreateTopicAsync(string brokers, string topic, int partitions)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = brokers }).Build();
        await Until(async () =>
        {
            try
            {
                await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = partitions, ReplicationFactor = 1 }]);
            }
            catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
            {
            }
            catch (KafkaException)
            {
                return false;
            }

            var metadata = admin.GetMetadata(topic, TimeSpan.FromSeconds(5)).Topics.Single();
            return metadata.Error.Code == ErrorCode.NoError && metadata.Partitions.Count == partitions && metadata.Partitions.All(p => p.Leader >= 0);
        });
    }

    /// <summary>Waits until the group's committed offsets add up to <c>Total</c> for each topic.</summary>
    private static async Task WaitForCommittedAsync(string brokers, string group, params (string Topic, long Total)[] expected)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = brokers }).Build();
        await Until(async () =>
        {
            var offsets = (await admin.ListConsumerGroupOffsetsAsync([new ConsumerGroupTopicPartitions(group, null)])).Single().Partitions;
            return expected.All(e => offsets.Where(o => o.Topic == e.Topic && o.Offset >= 0).Sum(o => o.Offset.Value) == e.Total);
        });
    }

    private static async Task<List<EventDto>> WaitForEventsAsync(TellTailFactory server, string run, int count)
    {
        var client = server.CreateAuthenticatedClient();
        var filter = Uri.EscapeDataString($"@Message ci_contains '{run}'");
        List<EventDto> events = [];
        await Until(async () =>
        {
            events = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct))!.Events;
            return events.Count >= count;
        });

        // A moment more, so an event stored twice would show up too.
        await Task.Delay(500, Ct);
        return (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct))!.Events;
    }

    private static byte[] OtlpRequest(params string[] messages)
    {
        var scope = new ScopeLogs();
        scope.LogRecords.AddRange(messages.Select(m => new LogRecord { Body = new AnyValue { StringValue = m }, SeverityNumber = SeverityNumber.Info }));
        var request = new ExportLogsServiceRequest
        {
            ResourceLogs =
            {
                new ResourceLogs
                {
                    Resource = new OpenTelemetry.Proto.Resource.V1.Resource { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "checkout" } } } },
                    ScopeLogs = { scope },
                },
            },
        };
        return OtlpPayload.Encode(request, OtlpEncoding.Protobuf);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(250, Ct);
        }
    }
}
