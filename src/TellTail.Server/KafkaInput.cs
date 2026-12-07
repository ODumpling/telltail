using Confluent.Kafka;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;

namespace TellTail.Server;

public static class KafkaIngest
{
    /// <summary>Registers the Kafka consumers (<see cref="KafkaInputOptions"/>); none run unless configured.</summary>
    public static IHostApplicationBuilder AddKafkaIngest(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<KafkaInputOptions>()
            .BindConfiguration(KafkaInputOptions.SectionName)
            .Configure<IConfiguration>((options, configuration) => options.Consumers = InputValidation.Bind<KafkaConsumerOptions>(
                configuration, $"{KafkaInputOptions.SectionName}:Consumers", (consumer, key) => consumer.Key = key))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<KafkaInputOptions>, KafkaInputOptionsValidator>();
        builder.Services.AddSingleton<IKafkaClientFactory, ConfluentKafkaClientFactory>();
        builder.Services.AddSingleton<KafkaInputs>();
        // Registered after the batch writer, so it stops (and stops reading) before the writer drains the queue.
        builder.Services.AddHostedService(sp => sp.GetRequiredService<KafkaInputs>());
        return builder;
    }
}

/// <summary>
/// The configured Kafka consumers (<see cref="KafkaInputOptions"/>), one <see cref="KafkaConsumer"/> each. Every node
/// runs them: the consumer group spreads the topics' partitions over the nodes, and over again when one joins or leaves.
/// </summary>
internal sealed class KafkaInputs(
    IOptions<KafkaInputOptions> options,
    IOptions<ClusterOptions> cluster,
    IKafkaClientFactory clients,
    IInputSink sink,
    IngestMetrics metrics,
    InputStatuses statuses,
    TimeProvider time,
    ILoggerFactory loggers) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clientId = $"telltail-{cluster.Value.Node}";
        var consumers = options.Value.Consumers.Select(o => new KafkaConsumer(
            o, clients, sink, metrics.Kafka, statuses.Get("kafka", o.Name!), clientId, time, loggers.CreateLogger<KafkaConsumer>()));
        // Their own threads: Consume blocks.
        return Task.WhenAll(consumers.Select(c => Task.Factory.StartNew(
            () => c.RunAsync(stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));
    }
}

/// <summary>A message read from Kafka: where it is and its value (null for a tombstone).</summary>
internal sealed record KafkaRecord(TopicPartition Partition, long Offset, byte[]? Value);

/// <summary>The Kafka client a <see cref="KafkaConsumer"/> drives (a seam: the tests use a fake one).</summary>
internal interface IKafkaClient : IDisposable
{
    void Subscribe(IReadOnlyList<string> topics);

    /// <summary>The next message, or null when none came within <paramref name="timeout"/>. Rebalances happen in here.</summary>
    KafkaRecord? Consume(TimeSpan timeout);

    /// <summary>The partitions revoked or lost since the last call.</summary>
    IReadOnlyList<TopicPartition> TakeRevoked();

    IReadOnlyList<TopicPartition> Assignment { get; }

    /// <summary>Commits the next offsets to read (synchronously); throws when the broker refused them.</summary>
    void Commit(IReadOnlyList<TopicPartitionOffset> offsets);

    /// <summary>Reads <paramref name="offset"/>'s partition again from that offset.</summary>
    void Seek(TopicPartitionOffset offset);

    void Pause(IReadOnlyList<TopicPartition> partitions);

    void Resume(IReadOnlyList<TopicPartition> partitions);

    /// <summary>Messages not yet read on the assigned partitions (from the high watermarks last fetched); null when unknown.</summary>
    long? Lag();

    /// <summary>Leaves the group (its partitions go to other members at once), committing nothing.</summary>
    void Close();
}

/// <summary>Creates the <see cref="IKafkaClient"/> of a consumer.</summary>
internal interface IKafkaClientFactory
{
    /// <param name="onError">Called (on the consuming thread) with each error the client reports, and whether it's fatal.</param>
    IKafkaClient Create(KafkaConsumerOptions options, string clientId, Action<string, bool> onError);
}

/// <summary>
/// Reads one consumer's topics in batches: a batch is decoded (<see cref="InputPayloads"/>), stored
/// (<see cref="IInputSink"/>) and only then are its offsets committed, so every message is stored at least once.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Messages that can't be read (and those over <see cref="KafkaConsumerOptions.MaxMessageBytes"/>) are counted and
/// committed with the batch: they never hold up their partition.</item>
/// <item>A batch that can't be stored (the store failed, the API key is revoked) isn't committed: its partitions are read
/// again from its first messages after a back-off (1 s, doubling to 30 s).</item>
/// <item>While the ingest queue is full, the assigned partitions are paused and the client is still polled (so the
/// group keeps this member); a partition assigned meanwhile is paused too.</item>
/// <item>Partitions revoked before their messages were stored are dropped from the batch (their next owner reads them);
/// those revoked while it was being stored aren't committed, so their next owner stores them again: a rebalance, or a
/// node stopping, can store messages twice. So can a commit that fails.</item>
/// <item>A client failure (a fatal error, a broker refusing the group) closes the client and starts it again after the
/// back-off.</item>
/// </list>
/// </remarks>
internal sealed partial class KafkaConsumer(
    KafkaConsumerOptions options,
    IKafkaClientFactory clients,
    IInputSink sink,
    KafkaInputMetrics metrics,
    InputStatus status,
    string clientId,
    TimeProvider time,
    ILogger<KafkaConsumer> logger)
{
    /// <summary>A batch is stored once its messages take this many bytes, whatever <see cref="KafkaConsumerOptions.MaxBatchMessages"/> says.</summary>
    public const long MaxBatchBytes = 16 * 1024 * 1024;

    internal static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan MinBackOff = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxBackOff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RoomPoll = TimeSpan.FromMilliseconds(250);

    private readonly string _name = options.Name!;
    private readonly List<(string Name, System.Text.Json.JsonElement Value)> _properties = InputPayloads.Properties(options.Properties);
    private readonly List<TopicPartition> _paused = [];
    private TimeSpan _backOff = MinBackOff;
    private string? _fatal;
    private DateTimeOffset _warnedAt = DateTimeOffset.MinValue;

    /// <summary>Runs until <paramref name="stoppingToken"/> fires, starting the client again after a failure.</summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            IKafkaClient? client = null;
            try
            {
                _fatal = null;
                client = clients.Create(options, clientId, OnClientError);
                client.Subscribe(options.TopicList);
                LogStarted(_name, string.Join(", ", options.TopicList), options.GroupId);
                await ConsumeAsync(client, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                metrics.Failed(_name, "client");
                status.Failed(time.GetUtcNow(), $"The Kafka client failed: {ex.Message}");
                LogClientFailed(ex, _name, _backOff);
                await BackOffAsync(stoppingToken);
            }
            finally
            {
                Close(client);
            }
        }
    }

    private void Close(IKafkaClient? client)
    {
        if (client is null)
        {
            return;
        }

        try
        {
            client.Close();
        }
        catch (Exception ex)
        {
            LogCloseFailed(ex, _name);
        }

        client.Dispose();
    }

    /// <summary>Consumes until stopped (throws <see cref="OperationCanceledException"/>) or the client fails.</summary>
    internal async Task ConsumeAsync(IKafkaClient client, CancellationToken cancellationToken)
    {
        var pending = new List<KafkaRecord>();
        long bytes = 0;
        var deadline = DateTimeOffset.MaxValue;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = time.GetUtcNow();
            var wait = pending.Count == 0 ? PollTimeout : Clamp(deadline - now);
            var record = client.Consume(wait);
            if (_fatal is { } fatal)
            {
                throw new KafkaException(new Error(ErrorCode.Local_Fatal, fatal, isFatal: true));
            }

            DropRevoked(client, pending);
            if (record is not null)
            {
                if (pending.Count == 0)
                {
                    deadline = time.GetUtcNow() + options.MaxBatchDelay;
                }

                pending.Add(record);
                bytes += record.Value?.Length ?? 0;
            }

            if (pending.Count > 0 && (pending.Count >= options.MaxBatchMessages || bytes >= MaxBatchBytes || time.GetUtcNow() >= deadline))
            {
                await FlushAsync(client, pending, bytes, cancellationToken);

                // Off the thread that completed the store (its continuation may run inline): this loop only yields here.
                await Task.Yield();
                pending.Clear();
                bytes = 0;
                deadline = DateTimeOffset.MaxValue;
            }

            status.Backlog = client.Lag() ?? -1;
            if (record is null && client.Assignment.Count > 0)
            {
                // Idle and still assigned partitions a while after an error: the client recovered from it.
                status.Recovered(time.GetUtcNow(), WarningInterval);
            }
        }
    }

    private static TimeSpan Clamp(TimeSpan wait) => wait <= TimeSpan.Zero ? TimeSpan.Zero : wait > PollTimeout ? PollTimeout : wait;

    /// <summary>Stores <paramref name="batch"/>, then commits its offsets; on failure, rewinds its partitions to read it again.</summary>
    private async Task FlushAsync(IKafkaClient client, List<KafkaRecord> batch, long bytes, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var events = new List<LogEvent>();
        int malformed = 0, tooLarge = 0;
        foreach (var record in batch)
        {
            if (record.Value is not { Length: > 0 } value)
            {
                continue;
            }

            if (value.Length > options.MaxMessageBytes)
            {
                tooLarge++;
                continue;
            }

            malformed += InputPayloads.DecodeMessage(value, options.Format, now, events);
        }

        try
        {
            await sink.StoreAsync(InputPayloads.WithProperties(events, _properties), options.ApiKey, c => WaitForRoom(client, c), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            metrics.Failed(_name, "store");
            status.Failed(time.GetUtcNow(), ex is InputKeyException ? ex.Message : $"Storing a batch failed: {ex.Message}");
            LogStoreFailed(ex, _name, batch.Count, _backOff);
            DropRevoked(client, batch);
            var assigned = client.Assignment.ToHashSet();
            foreach (var first in batch.GroupBy(r => r.Partition).Select(g => new TopicPartitionOffset(g.Key, g.Min(r => r.Offset))))
            {
                if (assigned.Contains(first.TopicPartition))
                {
                    client.Seek(first);
                }
            }

            ResumePaused(client);
            await BackOffAsync(cancellationToken);
            return;
        }

        ResumePaused(client);

        // Revoked while being stored: no longer this member's to commit (their next owner reads them again).
        DropRevoked(client, batch);
        var offsets = batch.GroupBy(r => r.Partition).Select(g => new TopicPartitionOffset(g.Key, g.Max(r => r.Offset) + 1)).ToList();
        if (offsets.Count > 0)
        {
            try
            {
                client.Commit(offsets);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Stored: the next owner of these partitions may read (and store) them again.
                metrics.Failed(_name, "commit");
                status.Failed(time.GetUtcNow(), $"Committing offsets failed: {ex.Message}");
                LogCommitFailed(ex, _name);
                return;
            }
        }

        metrics.Consumed(_name, batch.Count, bytes);
        metrics.Malformed(_name, malformed, "invalid");
        metrics.Malformed(_name, tooLarge, "too_large");
        metrics.Stored(_name, events.Count);
        status.Succeeded(time.GetUtcNow());
        _backOff = MinBackOff;
    }

    /// <summary>
    /// The ingest queue is full: pause the assigned partitions and poll the client a moment (it stays in its group). A
    /// message from a partition assigned since is put back (read again from it) and its partition paused too.
    /// </summary>
    private Task WaitForRoom(IKafkaClient client, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var unpaused = client.Assignment.Except(_paused).ToList();
        if (unpaused.Count > 0)
        {
            client.Pause(unpaused);
            _paused.AddRange(unpaused);
        }

        if (client.Consume(RoomPoll) is { } record)
        {
            client.Seek(new TopicPartitionOffset(record.Partition, record.Offset));
            if (!_paused.Contains(record.Partition))
            {
                client.Pause([record.Partition]);
                _paused.Add(record.Partition);
            }
        }

        return Task.CompletedTask;
    }

    private void ResumePaused(IKafkaClient client)
    {
        if (_paused.Count == 0)
        {
            return;
        }

        var assigned = client.Assignment.ToHashSet();
        var resume = _paused.Where(assigned.Contains).ToList();
        _paused.Clear();
        if (resume.Count > 0)
        {
            client.Resume(resume);
        }
    }

    private static void DropRevoked(IKafkaClient client, List<KafkaRecord> batch)
    {
        var revoked = client.TakeRevoked();
        if (revoked.Count > 0)
        {
            var set = revoked.ToHashSet();
            batch.RemoveAll(r => set.Contains(r.Partition));
        }
    }

    private async Task BackOffAsync(CancellationToken cancellationToken)
    {
        var delay = _backOff;
        _backOff = _backOff * 2 > MaxBackOff ? MaxBackOff : _backOff * 2;
        try
        {
            await Task.Delay(delay, time, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void OnClientError(string reason, bool fatal)
    {
        status.Failed(time.GetUtcNow(), reason);
        if (fatal)
        {
            _fatal = reason;
            return;
        }

        var now = time.GetUtcNow();
        if (now - _warnedAt >= WarningInterval)
        {
            _warnedAt = now;
            LogClientError(_name, reason);
        }
    }

    [LoggerMessage(LogLevel.Information, "Kafka consumer {Name} reading {Topics} as group {GroupId}")]
    private partial void LogStarted(string name, string topics, string groupId);

    [LoggerMessage(LogLevel.Warning, "Kafka consumer {Name}: {Reason} (repeats within a minute not logged)")]
    private partial void LogClientError(string name, string reason);

    [LoggerMessage(LogLevel.Error, "Kafka consumer {Name} failed; starting it again in {BackOff}")]
    private partial void LogClientFailed(Exception exception, string name, TimeSpan backOff);

    [LoggerMessage(LogLevel.Warning, "Kafka consumer {Name}: closing the client failed")]
    private partial void LogCloseFailed(Exception exception, string name);

    [LoggerMessage(LogLevel.Error, "Kafka consumer {Name}: storing {Count} messages failed; reading them again in {BackOff}")]
    private partial void LogStoreFailed(Exception exception, string name, int count, TimeSpan backOff);

    [LoggerMessage(LogLevel.Warning, "Kafka consumer {Name}: committing offsets failed; the batch was stored and may be read again")]
    private partial void LogCommitFailed(Exception exception, string name);
}

/// <summary>The <see cref="IKafkaClient"/> of Confluent.Kafka (librdkafka).</summary>
internal sealed partial class ConfluentKafkaClientFactory(IHostEnvironment environment, ILogger<ConfluentKafkaClientFactory> logger) : IKafkaClientFactory
{
    public IKafkaClient Create(KafkaConsumerOptions options, string clientId, Action<string, bool> onError) =>
        new Client(Config(options, clientId, environment.ContentRootPath), options.Name!, onError, logger);

    /// <summary>
    /// The client settings: <see cref="KafkaConsumerOptions.Settings"/>, then the consumer's own (which win): offsets are
    /// committed by the consumer only, after storing.
    /// </summary>
    internal static ConsumerConfig Config(KafkaConsumerOptions options, string clientId, string contentRoot)
    {
        var config = new ConsumerConfig { PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky };
        foreach (var (name, value) in options.Settings)
        {
            config.Set(name.Trim(), value);
        }

        config.BootstrapServers = options.BootstrapServers!.Trim();
        config.GroupId = options.GroupId.Trim();
        config.ClientId = clientId;
        config.EnableAutoCommit = false;
        config.EnableAutoOffsetStore = false;
        config.EnablePartitionEof = false;
        config.AutoOffsetReset = options.StartOffset == KafkaStartOffset.Earliest ? AutoOffsetReset.Earliest : AutoOffsetReset.Latest;
        config.SecurityProtocol = options.SecurityProtocol switch
        {
            KafkaSecurityProtocol.Ssl => SecurityProtocol.Ssl,
            KafkaSecurityProtocol.SaslPlaintext => SecurityProtocol.SaslPlaintext,
            KafkaSecurityProtocol.SaslSsl => SecurityProtocol.SaslSsl,
            _ => SecurityProtocol.Plaintext,
        };
        if (options.SecurityProtocol is KafkaSecurityProtocol.SaslPlaintext or KafkaSecurityProtocol.SaslSsl)
        {
            config.SaslMechanism = options.SaslMechanism switch
            {
                KafkaSaslMechanism.ScramSha256 => SaslMechanism.ScramSha256,
                KafkaSaslMechanism.ScramSha512 => SaslMechanism.ScramSha512,
                _ => SaslMechanism.Plain,
            };
            config.SaslUsername = options.SaslUsername;
            config.SaslPassword = options.SaslPassword;
        }

        if (!string.IsNullOrWhiteSpace(options.CaPath))
        {
            config.SslCaLocation = Path.GetFullPath(options.CaPath.Trim(), contentRoot);
        }

        return config;
    }

    private sealed class Client : IKafkaClient
    {
        private readonly IConsumer<Ignore, byte[]> _consumer;
        private readonly List<TopicPartition> _revoked = [];
        private readonly Action<string, bool> _onError;

        public Client(ConsumerConfig config, string name, Action<string, bool> onError, ILogger logger)
        {
            _onError = onError;

            // The log handler takes librdkafka's own log (to stderr unless handled): its warnings and worse as warnings,
            // the rest as debug.
            _consumer = new ConsumerBuilder<Ignore, byte[]>(config)
                .SetErrorHandler((_, error) => onError(error.Reason, error.IsFatal))
                .SetLogHandler((_, message) =>
                {
                    if (message.Level <= SyslogLevel.Warning)
                    {
                        LogClient(logger, LogLevel.Warning, name, message.Facility, message.Message);
                    }
                    else if (logger.IsEnabled(LogLevel.Debug))
                    {
                        LogClient(logger, LogLevel.Debug, name, message.Facility, message.Message);
                    }
                })
                .SetPartitionsRevokedHandler((_, partitions) => _revoked.AddRange(partitions.Select(p => p.TopicPartition)))
                .SetPartitionsLostHandler((_, partitions) => _revoked.AddRange(partitions.Select(p => p.TopicPartition)))
                .Build();
        }

        public IReadOnlyList<TopicPartition> Assignment => _consumer.Assignment;

        public void Subscribe(IReadOnlyList<string> topics) => _consumer.Subscribe(topics);

        public KafkaRecord? Consume(TimeSpan timeout)
        {
            try
            {
                var result = _consumer.Consume(timeout);
                return result is null || result.IsPartitionEOF ? null : new KafkaRecord(result.TopicPartition, result.Offset.Value, result.Message.Value);
            }
            catch (ConsumeException ex) when (!ex.Error.IsFatal)
            {
                // A topic or partition error (an unknown topic, say): reported, and the client goes on.
                _onError(ex.Error.Reason, false);
                return null;
            }
        }

        public IReadOnlyList<TopicPartition> TakeRevoked()
        {
            if (_revoked.Count == 0)
            {
                return [];
            }

            var revoked = _revoked.ToList();
            _revoked.Clear();
            return revoked;
        }

        public void Commit(IReadOnlyList<TopicPartitionOffset> offsets) => _consumer.Commit(offsets);

        public void Seek(TopicPartitionOffset offset) => _consumer.Seek(offset);

        public void Pause(IReadOnlyList<TopicPartition> partitions) => _consumer.Pause(partitions);

        public void Resume(IReadOnlyList<TopicPartition> partitions) => _consumer.Resume(partitions);

        public long? Lag()
        {
            long? lag = null;
            foreach (var partition in _consumer.Assignment)
            {
                var high = _consumer.GetWatermarkOffsets(partition).High;
                var position = _consumer.Position(partition);
                if (high == Offset.Unset || position == Offset.Unset)
                {
                    continue;
                }

                lag = (lag ?? 0) + Math.Max(0, high.Value - position.Value);
            }

            return lag;
        }

        public void Close() => _consumer.Close();

        public void Dispose() => _consumer.Dispose();
    }

    [LoggerMessage("Kafka consumer {Name}: {Facility}: {Message}")]
    private static partial void LogClient(ILogger logger, LogLevel level, string name, string facility, string message);
}
