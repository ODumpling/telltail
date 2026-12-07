using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Data;
using TellTail.Data.Errors;
using TellTail.Ingest.Errors;

namespace TellTail.Server;

/// <summary>
/// Keeps the metadata's error groups (<see cref="ErrorGroup"/>) up with what this node ingests: once a batch with an error
/// group is committed, a group the metadata doesn't have yet gets its row (titled from that occurrence, first seen then),
/// and a resolved group with an occurrence after it was resolved is reopened as regressed. Off the ingest path: committed
/// occurrences are queued (a bounded queue; when full, what doesn't fit waits for the next occurrence) and written by a
/// background loop, so a slow or failing metadata store never holds ingest back.
/// </summary>
/// <remarks>
/// Each node remembers the groups it has seen (at most <see cref="MaxKnown"/>; forgotten all at once past that, and on a
/// metadata restore), so a group costs one lookup per node, not one per occurrence. Groups resolved on another node are
/// learnt within <see cref="RefreshInterval"/>; a regression an occurrence on this node causes meanwhile is caught by the
/// next occurrence after that. Regressing is conditional on the group still being resolved as of the time read, so a
/// concurrent resolve or reopen wins.
/// </remarks>
public sealed partial class ErrorGroupTracker(
    IServiceScopeFactory scopes, MetadataRestoreGate restores, TimeProvider time, ILogger<ErrorGroupTracker> logger)
    : BackgroundService, ICommittedEventsListener, ICommittedSpansListener
{
    /// <summary>Most groups a node remembers.</summary>
    public const int MaxKnown = 100_000;

    /// <summary>Occurrences waiting to be written, at most.</summary>
    public const int QueueCapacity = 10_000;

    /// <summary>How often groups resolved elsewhere are read.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private const int MaxBatch = 500;

    private readonly Channel<Occurrence> _queue = Channel.CreateBounded<Occurrence>(
        new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    // Fingerprint -> when it was resolved (null when not resolved), as this node last read it.
    private readonly ConcurrentDictionary<string, DateTimeOffset?> _known = new(StringComparer.Ordinal);

    // Fingerprints queued and not written yet: one occurrence each is enough.
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.Ordinal);

    private long _generation = -1;
    private long _queueFullLoggedAt;
    private int _idle = 1;
    private TaskCompletionSource _drained = NewDrained();

    public void OnCommitted(IReadOnlyList<LogEvent> events)
    {
        foreach (var e in events)
        {
            if (e.ErrorGroup is { } group)
            {
                Observe(new Occurrence(group, e.Timestamp, e, null));
            }
        }
    }

    public void OnCommitted(IReadOnlyList<Span> spans)
    {
        foreach (var s in spans)
        {
            if (s.ErrorGroup is { } group)
            {
                Observe(new Occurrence(group, s.Start, null, s));
            }
        }
    }

    /// <summary>A status this node just set: what regresses the group from now on.</summary>
    public void StatusChanged(ErrorGroup group) => _known[group.Fingerprint] = group.Status == ErrorGroupStatus.Resolved ? group.ResolvedAt : null;

    /// <summary>For tests: completes once every occurrence observed so far is written (or given up on).</summary>
    internal Task WhenIdleAsync()
    {
        lock (_queue)
        {
            return _idle == 1 && _queued.IsEmpty ? Task.CompletedTask : _drained.Task;
        }
    }

    private void Observe(Occurrence occurrence)
    {
        if (_known.TryGetValue(occurrence.Fingerprint, out var resolvedAt) && (resolvedAt is not { } at || occurrence.At <= at))
        {
            return;
        }

        if (_queued.TryAdd(occurrence.Fingerprint, 0))
        {
            lock (_queue)
            {
                if (_idle == 1)
                {
                    _idle = 0;
                    _drained = NewDrained();
                }
            }

            if (!_queue.Writer.TryWrite(occurrence))
            {
                _queued.TryRemove(occurrence.Fingerprint, out _);
                // Once a minute at most: a full queue is a burst of new groups, one warning is enough.
                var now = time.GetTimestamp();
                var last = Interlocked.Read(ref _queueFullLoggedAt);
                if ((last == 0 || time.GetElapsedTime(last, now) >= TimeSpan.FromMinutes(1)) && Interlocked.CompareExchange(ref _queueFullLoggedAt, now, last) == last)
                {
                    LogQueueFull();
                }
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var refreshed = DateTimeOffset.MinValue;
        var batch = new List<Occurrence>(MaxBatch);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (time.GetUtcNow() - refreshed >= RefreshInterval)
                {
                    await RefreshAsync(stoppingToken);
                    refreshed = time.GetUtcNow();
                }

                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    wait.CancelAfter(RefreshInterval);
                    try
                    {
                        if (!_queue.Reader.TryPeek(out _))
                        {
                            SetIdle();
                        }

                        await _queue.Reader.WaitToReadAsync(wait.Token);
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        continue;
                    }
                }

                while (batch.Count < MaxBatch && _queue.Reader.TryRead(out var occurrence))
                {
                    batch.Add(occurrence);
                }

                await WriteAsync(batch, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // The fingerprints stay unknown, so their next occurrences try again.
                LogWriteFailed(ex, batch.Count);
            }
            finally
            {
                foreach (var occurrence in batch)
                {
                    _queued.TryRemove(occurrence.Fingerprint, out _);
                }

                batch.Clear();
            }
        }
    }

    private void SetIdle()
    {
        lock (_queue)
        {
            if (_queued.IsEmpty)
            {
                _idle = 1;
                _drained.TrySetResult();
            }
        }
    }

    // Groups resolved elsewhere (or reopened) since this node read them; everything again after a restore.
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        ForgetIfRestored();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var resolved = await db.ErrorGroups.AsNoTracking()
            .Where(g => g.Status == ErrorGroupStatus.Resolved)
            .Select(g => new { g.Fingerprint, g.ResolvedAt })
            .ToDictionaryAsync(g => g.Fingerprint, g => g.ResolvedAt, StringComparer.Ordinal, cancellationToken);
        foreach (var (fingerprint, resolvedAt) in _known)
        {
            if (resolvedAt is not null && !resolved.ContainsKey(fingerprint))
            {
                _known[fingerprint] = null;
            }
        }

        foreach (var (fingerprint, resolvedAt) in resolved)
        {
            _known[fingerprint] = resolvedAt;
        }
    }

    private void ForgetIfRestored()
    {
        var generation = restores.Generation;
        if (Interlocked.Exchange(ref _generation, generation) != generation || _known.Count > MaxKnown)
        {
            _known.Clear();
        }
    }

    private async Task WriteAsync(List<Occurrence> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return;
        }

        ForgetIfRestored();
        var generation = restores.Generation;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var fingerprints = batch.Select(o => o.Fingerprint).Distinct().ToList();
        var existing = await db.ErrorGroups.AsNoTracking()
            .Where(g => fingerprints.Contains(g.Fingerprint))
            .ToDictionaryAsync(g => g.Fingerprint, StringComparer.Ordinal, cancellationToken);

        using var hold = await restores.TryEnterAsync(generation, cancellationToken);
        if (hold is null)
        {
            // Read before a restore: nothing of it is written; the next occurrences start over.
            return;
        }

        var now = time.GetUtcNow();
        var added = new List<ErrorGroup>();
        foreach (var occurrence in batch)
        {
            if (existing.TryGetValue(occurrence.Fingerprint, out var group))
            {
                if (group.Status == ErrorGroupStatus.Resolved && group.ResolvedAt is { } resolvedAt && occurrence.At > resolvedAt)
                {
                    await RegressAsync(db, group, occurrence.At, now, cancellationToken);
                }
                else
                {
                    _known[group.Fingerprint] = group.Status == ErrorGroupStatus.Resolved ? group.ResolvedAt : null;
                }
            }
            else if (New(occurrence) is { } created)
            {
                added.Add(created);
            }
        }

        if (added.Count > 0)
        {
            await AddAsync(db, added, cancellationToken);
        }
    }

    // Only if it is still resolved as read: a resolve or reopen since wins.
    private async Task RegressAsync(MetadataDbContext db, ErrorGroup group, DateTimeOffset at, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var resolvedAt = group.ResolvedAt;
        var changed = await db.ErrorGroups
            .Where(g => g.Fingerprint == group.Fingerprint && g.Status == ErrorGroupStatus.Resolved && g.ResolvedAt == resolvedAt)
            .ExecuteUpdateAsync(
                s => s.SetProperty(g => g.Status, ErrorGroupStatus.Unresolved)
                    .SetProperty(g => g.RegressedAt, at)
                    .SetProperty(g => g.StatusChangedAt, now)
                    .SetProperty(g => g.StatusChangedBy, (string?)null),
                cancellationToken);
        if (changed > 0)
        {
            LogRegressed(group.Fingerprint, group.Title);
            _known[group.Fingerprint] = null;
        }
        else
        {
            // Changed meanwhile: read it again with its next occurrence.
            _known.TryRemove(group.Fingerprint, out _);
        }
    }

    // Another node may add the same group at the same time: then each is added on its own, and one that exists is kept.
    private async Task AddAsync(MetadataDbContext db, List<ErrorGroup> added, CancellationToken cancellationToken)
    {
        db.ErrorGroups.AddRange(added);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (added.Count > 1)
        {
            db.ChangeTracker.Clear();
            foreach (var group in added)
            {
                db.ErrorGroups.Add(group);
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                }

                db.ChangeTracker.Clear();
            }
        }
        catch (DbUpdateException)
        {
        }

        foreach (var group in added)
        {
            _known.TryAdd(group.Fingerprint, null);
        }
    }

    private static ErrorGroup? New(Occurrence occurrence)
    {
        var signature = occurrence.Event is { } e ? ErrorFingerprints.Of(e) : ErrorFingerprints.Of(occurrence.Span!);
        if (signature is null || signature.Fingerprint != occurrence.Fingerprint)
        {
            return null;
        }

        return new ErrorGroup
        {
            Fingerprint = signature.Fingerprint,
            Source = signature.Source == ErrorSource.Span ? ErrorGroupSource.Span : ErrorGroupSource.Event,
            Title = Cut(signature.Title, ErrorGroup.MaxTitleLength),
            Type = signature.Type is null ? null : Cut(signature.Type, ErrorGroup.MaxTypeLength),
            Culprit = signature.Culprit is null ? null : Cut(signature.Culprit, ErrorGroup.MaxCulpritLength),
            FirstSeenAt = occurrence.At,
            Status = ErrorGroupStatus.Unresolved,
        };
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];

    private static TaskCompletionSource NewDrained() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One occurrence of a group: the event or span it is, and its time.</summary>
    private sealed record Occurrence(string Fingerprint, DateTimeOffset At, LogEvent? Event, Span? Span);

    [LoggerMessage(LogLevel.Warning, "The error group queue is full; groups seen meanwhile are recorded with their next occurrence")]
    private partial void LogQueueFull();

    [LoggerMessage(LogLevel.Warning, "Recording {Count} error group occurrences failed; they are retried with the next occurrences")]
    private partial void LogWriteFailed(Exception exception, int count);

    [LoggerMessage(LogLevel.Information, "Error group {Fingerprint} ({Title}) regressed: it occurred again after it was resolved")]
    private partial void LogRegressed(string fingerprint, string title);
}
