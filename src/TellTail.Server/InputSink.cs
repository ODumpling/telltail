using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Core.Events;
using TellTail.Data.ApiKeys;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>Where the pull inputs (<see cref="KafkaInputs"/>, <see cref="S3Inputs"/>) store what they read.</summary>
public interface IInputSink
{
    /// <summary>
    /// Stores <paramref name="events"/> as HTTP ingest with the API key whose token is <paramref name="apiKey"/> would
    /// (none: as syslog does), and returns once they are durably stored. While the ingest queue is full it waits
    /// <see cref="IngestOptions.RetryAfter"/> and tries again (a Kafka consumer polls its client meanwhile). Throws when they
    /// were not stored: <see cref="InputKeyException"/> when the key can't be used, <see cref="OperationCanceledException"/>
    /// when the server is stopping, or the store's failure.
    /// </summary>
    Task StoreAsync(IReadOnlyList<LogEvent> events, string? apiKey, CancellationToken cancellationToken);
}

/// <summary>The configured API key of an input is unknown, revoked or can't ingest: nothing is stored until it's fixed.</summary>
public sealed class InputKeyException(string message) : Exception(message);

/// <summary>
/// <see cref="IInputSink"/>: the key's minimum level and applied properties (<see cref="ApiKeyIngest"/>), then the
/// global and the key's parsing pipeline, ingest filters and redaction rules, then the <see cref="IngestQueue"/>, as for
/// HTTP ingest. Keys are looked up by their token's hash and kept for <see cref="KeyRefreshInterval"/>, so a revoked or
/// changed key takes effect within it.
/// </summary>
public sealed class InputSink(
    IngestQueue queue,
    ParsingPipelines pipelines,
    IngestFilters filters,
    IngestRedaction redaction,
    IServiceScopeFactory scopes,
    IOptions<IngestOptions> ingestOptions,
    FailureText failures,
    TimeProvider time) : IInputSink
{
    public static readonly TimeSpan KeyRefreshInterval = IngestFilters.RefreshInterval;

    private readonly ConcurrentDictionary<string, (ApiKey? Key, DateTimeOffset At)> _keys = new(StringComparer.Ordinal);

    public async Task StoreAsync(IReadOnlyList<LogEvent> events, string? apiKey, CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return;
        }

        var key = string.IsNullOrWhiteSpace(apiKey) ? null : await FindKeyAsync(apiKey.Trim(), cancellationToken);
        if (key is not null)
        {
            events = ApiKeyIngest.Apply(events, key);
        }

        events = await pipelines.ApplyAsync(events, key, cancellationToken);
        events = await filters.ApplyAsync(events, key, cancellationToken);
        if (events.Count == 0)
        {
            return;
        }

        events = (await redaction.GetAsync(key, cancellationToken)).Apply(events);

        // A batch larger than the queue goes in parts, one after the other.
        var retryAfter = ingestOptions.Value.RetryAfter > TimeSpan.FromMilliseconds(50) ? ingestOptions.Value.RetryAfter : TimeSpan.FromMilliseconds(50);
        for (var start = 0; start < events.Count; start += queue.Capacity)
        {
            IReadOnlyList<LogEvent> part = start == 0 && events.Count <= queue.Capacity
                ? events
                : [.. events.Skip(start).Take(queue.Capacity)];
            while (true)
            {
                var result = queue.TryEnqueue(part, out var committed);
                if (result == EnqueueResult.Accepted)
                {
                    try
                    {
                        await committed.WaitAsync(cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && failures.Of(ex) is var text && text != ex.Message)
                    {
                        // The input's status shows what this says.
                        throw new InvalidOperationException(text, ex);
                    }

                    break;
                }

                // Over the storage or the rate limit, an input waits too: what it reads stays where it is.
                if (result is not (EnqueueResult.Full or EnqueueResult.Throttled or EnqueueResult.OverLimit))
                {
                    throw new OperationCanceledException("The server is shutting down.");
                }

                await Task.Delay(retryAfter, time, cancellationToken);
            }
        }
    }

    private async ValueTask<ApiKey> FindKeyAsync(string token, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (!_keys.TryGetValue(token, out var cached) || now - cached.At >= KeyRefreshInterval)
        {
            await using var scope = scopes.CreateAsyncScope();
            var key = UserAccessTokenService.IsAccessToken(token)
                ? null
                : await scope.ServiceProvider.GetRequiredService<ApiKeyService>().FindActiveAsync(token, cancellationToken);
            cached = (key, now);
            _keys[token] = cached;
        }

        return cached.Key switch
        {
            null => throw new InputKeyException("The ApiKey is not an active API key (unknown or revoked)."),
            { } key when !key.Permissions.HasFlag(ApiKeyPermissions.Ingest) => throw new InputKeyException($"The ApiKey ({key.Title}) has no ingest permission."),
            { IsPublic: true } key => throw new InputKeyException($"The ApiKey ({key.Title}) is a public (browser) key; inputs take a secret key."),
            { } key => key,
        };
    }
}

/// <summary>How one pull input is doing on this node, for its metrics and the <c>inputs</c> health check.</summary>
public sealed class InputStatus(string kind, string name)
{
    private readonly Lock _lock = new();
    private long _backlog = -1;

    /// <summary><c>kafka</c> or <c>s3</c>.</summary>
    public string Kind { get; } = kind;

    public string Name { get; } = name;

    /// <summary>
    /// Kafka: messages not yet read on the partitions this node reads; S3: objects listed but not yet read (on the
    /// leader). Negative while unknown (S3: not the leader).
    /// </summary>
    public long Backlog
    {
        get => Interlocked.Read(ref _backlog);
        set => Interlocked.Exchange(ref _backlog, value);
    }

    /// <summary>Why the input last failed, until it next succeeds.</summary>
    public string? LastError { get; private set; }

    public DateTimeOffset? LastErrorAt { get; private set; }

    /// <summary>When the input last stored a batch (Kafka) or finished a poll (S3).</summary>
    public DateTimeOffset? LastSuccessAt { get; private set; }

    public void Succeeded(DateTimeOffset at)
    {
        lock (_lock)
        {
            LastSuccessAt = at;
            LastError = null;
        }
    }

    public void Failed(DateTimeOffset at, string error)
    {
        lock (_lock)
        {
            LastError = error;
            LastErrorAt = at;
        }
    }

    /// <summary>Clears the error once it is at least <paramref name="after"/> old (the input has been working since).</summary>
    public void Recovered(DateTimeOffset at, TimeSpan after)
    {
        lock (_lock)
        {
            if (LastError is not null && at - LastErrorAt >= after)
            {
                LastError = null;
            }
        }
    }

    /// <summary>Not running here (S3: another node leads): no error, no backlog.</summary>
    public void Idle()
    {
        lock (_lock)
        {
            LastError = null;
            Backlog = -1;
        }
    }

    internal (string? Error, DateTimeOffset? At) Error()
    {
        lock (_lock)
        {
            return (LastError, LastErrorAt);
        }
    }
}

/// <summary>Every pull input's <see cref="InputStatus"/> on this node.</summary>
public sealed class InputStatuses
{
    private readonly ConcurrentDictionary<(string Kind, string Name), InputStatus> _statuses = new();

    public InputStatuses(IngestMetrics metrics) => metrics.ObserveInputBacklogs(this);

    public InputStatus Get(string kind, string name) => _statuses.GetOrAdd((kind, name), static k => new InputStatus(k.Kind, k.Name));

    public IReadOnlyList<InputStatus> All => [.. _statuses.Values.OrderBy(s => s.Kind, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)];

    internal IEnumerable<Measurement<long>> Backlogs(string kind) =>
        _statuses.Values.Where(s => s.Kind == kind && s.Backlog >= 0)
            .Select(s => new Measurement<long>(s.Backlog, new KeyValuePair<string, object?>("input", s.Name)));
}

/// <summary>Degraded while a pull input on this node is failing (its last attempt failed: a store, poll, commit or the client).</summary>
internal sealed class InputHealthCheck(InputStatuses statuses) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var failing = statuses.All.Select(s => (s, Error: s.Error())).Where(s => s.Error.Error is not null).ToList();
        return Task.FromResult(failing.Count == 0
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Degraded(string.Join("; ", failing.Select(f => $"{f.s.Kind} input '{f.s.Name}' last failed at {f.Error.At:O}: {f.Error.Error}"))));
    }
}
