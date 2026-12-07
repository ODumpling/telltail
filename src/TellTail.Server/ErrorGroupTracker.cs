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
/// background loop, so a slow or failing metadata store never holds ingest back. Ingest is acknowledged before this sees
/// an occurrence, so a group's row may lag its first occurrences (and a status change makes a missing row from storage).
/// </summary>
/// <remarks>
/// Each node remembers the groups it has seen (at most <see cref="MaxKnown"/>; a cache, forgotten all at once past that,
/// and on a metadata restore), so a group costs one lookup per node, not one per occurrence. Every
/// <see cref="RefreshInterval"/> it reads the groups whose status changed since its last read (by
/// <see cref="ErrorGroup.StatusChangedAt"/>, with <see cref="RefreshOverlap"/> for commits in flight and clocks a little
/// apart) and updates those it remembers, so a group resolved on another node is learnt within that; a regression an
/// occurrence on this node causes meanwhile is caught by the next occurrence after that. Regressing is conditional on the
/// group still being resolved as of the time read, so a concurrent resolve or reopen wins; and a status this node sets
/// (<see cref="StatusChanged"/>) isn't overwritten by what a read begun before it found. While one occurrence of a group
/// waits in the queue, later ones only move its time forward, so the newest decides a regression.
/// </remarks>
public sealed partial class ErrorGroupTracker(
    IServiceScopeFactory scopes, MetadataRestoreGate restores, TimeProvider time, ILogger<ErrorGroupTracker> logger)
    : BackgroundService, ICommittedEventsListener, ICommittedSpansListener
{
    /// <summary>Most groups a node remembers.</summary>
    public const int MaxKnown = 100_000;

    /// <summary>Occurrences waiting to be written, at most.</summary>
    public const int QueueCapacity = 10_000;

    /// <summary>How often status changes made elsewhere are read.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>How far before the last read each refresh reads again.</summary>
    public static readonly TimeSpan RefreshOverlap = TimeSpan.FromMinutes(1);

    private const int MaxBatch = 500;

    private readonly Channel<Occurrence> _queue = Channel.CreateBounded<Occurrence>(
        new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    // Fingerprint -> when it was resolved (null when not resolved), as this node last read or set it.
    private readonly ConcurrentDictionary<string, Known> _known = new(StringComparer.Ordinal);

    // Fingerprints queued and not taken for writing yet -> the oldest and newest occurrence times (UTC ticks) seen meanwhile:
    // one queued occurrence each is enough. The oldest is a new group's first sighting, the newest decides a regression.
    private readonly ConcurrentDictionary<string, (long First, long Last)> _queued = new(StringComparer.Ordinal);

    private long _generation = -1;

    // Bumped by each status this node sets (StatusChanged): a read begun before it doesn't overwrite it.
    private long _version;

    private long _queueFullLoggedAt;
    private long _observed;
    private int _idle = 1;
    private TaskCompletionSource _drained = NewDrained();
    private DateTimeOffset? _refreshedFrom;

    public void OnCommitted(IReadOnlyList<LogEvent> events)
    {
        foreach (var e in events)
        {
            if (e.ErrorGroup is { } group)
            {
                Observe(group, e.Timestamp, e, null);
            }
        }
    }

    public void OnCommitted(IReadOnlyList<Span> spans)
    {
        foreach (var s in spans)
        {
            if (s.ErrorGroup is { } group)
            {
                Observe(group, s.Start, null, s);
            }
        }
    }

    /// <summary>A status this node just set: what regresses the group from now on.</summary>
    public void StatusChanged(ErrorGroup group) =>
        _known[group.Fingerprint] = new Known(ResolvedAt(group.Status, group.ResolvedAt), Interlocked.Increment(ref _version));

    /// <summary>For tests: occurrences (events and spans with an error group) this node has been told were committed.</summary>
    internal long Observed => Interlocked.Read(ref _observed);

    /// <summary>For tests: completes once every occurrence observed so far is written (or given up on).</summary>
    internal Task WhenIdleAsync()
    {
        lock (_queue)
        {
            return _idle == 1 && _queued.IsEmpty ? Task.CompletedTask : _drained.Task;
        }
    }

    /// <summary>
    /// For tests: completes once at least <paramref name="count"/> occurrences have been observed in all (<see cref="Observed"/>)
    /// and every one is written. Ingest acknowledges a batch before its listeners run, so this, not <see cref="WhenIdleAsync"/>
    /// alone, is what covers the occurrences of a request that just returned.
    /// </summary>
    internal async Task WhenObservedAsync(long count, CancellationToken cancellationToken)
    {
        while (Observed < count)
        {
            await Task.Delay(10, cancellationToken);
        }

        await WhenIdleAsync().WaitAsync(cancellationToken);
    }

    private void Observe(string fingerprint, DateTimeOffset at, LogEvent? e, Span? s)
    {
        try
        {
            Enqueue(fingerprint, at, e, s);
        }
        finally
        {
            Interlocked.Increment(ref _observed);
        }
    }

    private void Enqueue(string fingerprint, DateTimeOffset at, LogEvent? e, Span? s)
    {
        if (_known.TryGetValue(fingerprint, out var known) && (known.ResolvedAt is not { } resolvedAt || at <= resolvedAt))
        {
            return;
        }

        var ticks = at.UtcTicks;
        while (!_queued.TryAdd(fingerprint, (ticks, ticks)))
        {
            // Already queued: its span of times widens. Taken for writing meanwhile (gone from the map): queued afresh.
            if (_queued.TryGetValue(fingerprint, out var queued)
                && ((queued.First <= ticks && ticks <= queued.Last)
                    || _queued.TryUpdate(fingerprint, (Math.Min(queued.First, ticks), Math.Max(queued.Last, ticks)), queued)))
            {
                return;
            }
        }

        // Worked out only for an occurrence that is queued (a known or already queued group needs none), and only its
        // signature is kept: not the event or span, which can be large.
        var occurrence = new Occurrence(fingerprint, at, Signature(fingerprint, e, s));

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

            SetIdle();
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
                    // Tried again a refresh interval later, failed or not: a failing store isn't read in a loop.
                    refreshed = time.GetUtcNow();
                    try
                    {
                        await RefreshAsync(stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    {
                        LogRefreshFailed(ex);
                    }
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
                    // Taken: a later occurrence queues afresh. The times seen while it was queued are the ones to write.
                    batch.Add(_queued.TryRemove(occurrence.Fingerprint, out var seen)
                        ? occurrence with { First = new DateTimeOffset(seen.First, TimeSpan.Zero), At = new DateTimeOffset(seen.Last, TimeSpan.Zero) }
                        : occurrence);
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
                batch.Clear();
            }
        }
    }

    private void SetIdle()
    {
        lock (_queue)
        {
            if (_queued.IsEmpty && !_queue.Reader.TryPeek(out _))
            {
                _idle = 1;
                _drained.TrySetResult();
            }
        }
    }

    // The groups whose status changed (anywhere) since the last read, less the overlap: those this node remembers are
    // updated, the rest are left to be read with their next occurrence. Everything is forgotten after a restore.
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        ForgetIfRestored();
        var started = time.GetUtcNow();
        if (_refreshedFrom is { } from && !_known.IsEmpty)
        {
            var since = from - RefreshOverlap;
            var readAt = Interlocked.Read(ref _version);
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var changed = await db.ErrorGroups.AsNoTracking()
                .Where(g => g.StatusChangedAt >= since)
                .Select(g => new { g.Fingerprint, g.Status, g.ResolvedAt })
                .ToListAsync(cancellationToken);
            foreach (var group in changed)
            {
                Remember(group.Fingerprint, group.Status, group.ResolvedAt, readAt, onlyKnown: true);
            }
        }

        _refreshedFrom = started;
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
        var readAt = Interlocked.Read(ref _version);
        var existing = await db.ErrorGroups.AsNoTracking()
            .Where(g => fingerprints.Contains(g.Fingerprint))
            .ToDictionaryAsync(g => g.Fingerprint, StringComparer.Ordinal, cancellationToken);

        using var hold = await restores.TryEnterAsync(generation, cancellationToken);
        if (hold is null)
        {
            // Read before a restore: nothing of it is written; the next occurrences start over.
            return;
        }

        var added = new List<ErrorGroup>();
        foreach (var occurrence in batch)
        {
            if (existing.TryGetValue(occurrence.Fingerprint, out var group))
            {
                if (group.Status == ErrorGroupStatus.Resolved && group.ResolvedAt is { } resolvedAt && occurrence.At > resolvedAt)
                {
                    // When it came back: the oldest occurrence after the resolve, as far as the batch tells.
                    await RegressAsync(db, group, occurrence.First > resolvedAt ? occurrence.First : occurrence.At, cancellationToken);
                }
                else
                {
                    Remember(group.Fingerprint, group.Status, group.ResolvedAt, readAt);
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
    private async Task RegressAsync(MetadataDbContext db, ErrorGroup group, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var resolvedAt = group.ResolvedAt;
        var before = Interlocked.Read(ref _version);

        // Taken just before the update: alerts read regressions up to a settle window before now.
        var now = time.GetUtcNow();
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
            Remember(group.Fingerprint, ErrorGroupStatus.Unresolved, null, before);
        }
        else
        {
            // Changed meanwhile: read it again with its next occurrence.
            _known.TryRemove(group.Fingerprint, out _);
        }
    }

    // Another node (or a status change, making a missing row) may add the same group at the same time: when the insert
    // fails, which groups exist is read again, and only those are remembered; the others are tried again with their
    // next occurrence.
    private async Task AddAsync(MetadataDbContext db, List<ErrorGroup> added, CancellationToken cancellationToken)
    {
        // Made now, just before they're saved: alerts read new groups up to a settle window before now.
        var created = time.GetUtcNow();
        foreach (var group in added)
        {
            group.CreatedAt = created;
        }

        db.ErrorGroups.AddRange(added);
        try
        {
            var readAt = Interlocked.Read(ref _version);
            await db.SaveChangesAsync(cancellationToken);
            foreach (var group in added)
            {
                _known.TryAdd(group.Fingerprint, new Known(null, readAt));
            }

            return;
        }
        catch (DbUpdateException ex)
        {
            db.ChangeTracker.Clear();
            var fingerprints = added.Select(g => g.Fingerprint).ToList();
            var readAt = Interlocked.Read(ref _version);
            var stored = await db.ErrorGroups.AsNoTracking()
                .Where(g => fingerprints.Contains(g.Fingerprint))
                .Select(g => new { g.Fingerprint, g.Status, g.ResolvedAt })
                .ToListAsync(cancellationToken);
            foreach (var group in stored)
            {
                Remember(group.Fingerprint, group.Status, group.ResolvedAt, readAt);
            }

            var missing = added.Where(g => stored.All(s => s.Fingerprint != g.Fingerprint)).ToList();
            if (missing.Count == 0)
            {
                return;
            }

            if (missing.Count == added.Count && added.Count == 1)
            {
                // Not a race: the row itself failed. Its next occurrence tries again.
                LogAddFailed(ex, added.Count);
                return;
            }

            // Some rows were made meanwhile: the others again, each on its own so one bad row doesn't keep out the rest.
            foreach (var group in missing)
            {
                group.CreatedAt = time.GetUtcNow();
                db.ErrorGroups.Add(group);
                try
                {
                    var before = Interlocked.Read(ref _version);
                    await db.SaveChangesAsync(cancellationToken);
                    _known.TryAdd(group.Fingerprint, new Known(null, before));
                }
                catch (DbUpdateException retry)
                {
                    LogAddFailed(retry, 1);
                }

                db.ChangeTracker.Clear();
            }
        }
    }

    // CreatedAt is set when it's saved.
    private static ErrorGroup? New(Occurrence occurrence) =>
        occurrence.Signature is { } signature ? Row(signature, occurrence.First, default) : null;

    // The event's or span's signature; null unless it has the fingerprint stored with it (its group gets no row from it).
    // It already worked out at ingest, so it doesn't throw here; if it did, the group must not stay marked queued.
    private static ErrorSignature? Signature(string fingerprint, LogEvent? e, Span? s)
    {
        try
        {
            var signature = e is not null ? ErrorFingerprints.Of(e) : ErrorFingerprints.Of(s!);
            return signature?.Fingerprint == fingerprint ? signature : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// What a read begun at <paramref name="readAt"/> (<see cref="Version"/> then) found, remembered unless this node set a
    /// status since (that is newer); with <paramref name="onlyKnown"/>, only for a group already remembered.
    /// </summary>
    internal void Remember(string fingerprint, ErrorGroupStatus status, DateTimeOffset? resolvedAt, long readAt, bool onlyKnown = false)
    {
        var value = new Known(ResolvedAt(status, resolvedAt), readAt);
        while (true)
        {
            if (!_known.TryGetValue(fingerprint, out var old))
            {
                if (onlyKnown || _known.TryAdd(fingerprint, value))
                {
                    return;
                }
            }
            else if (old.Version > readAt || _known.TryUpdate(fingerprint, value, old))
            {
                return;
            }
        }
    }

    /// <summary>For tests and reads: the version a read starts at (see <see cref="Remember"/>).</summary>
    internal long Version => Interlocked.Read(ref _version);

    /// <summary>For tests: when this node takes the group to be resolved (null: not resolved, or not remembered).</summary>
    internal DateTimeOffset? KnownResolvedAt(string fingerprint) => _known.TryGetValue(fingerprint, out var known) ? known.ResolvedAt : null;

    private static DateTimeOffset? ResolvedAt(ErrorGroupStatus status, DateTimeOffset? resolvedAt) =>
        status == ErrorGroupStatus.Resolved ? resolvedAt : null;

    /// <summary>A group's new row, from an occurrence's signature: unresolved, first seen at <paramref name="firstSeen"/>.</summary>
    internal static ErrorGroup Row(ErrorSignature signature, DateTimeOffset firstSeen, DateTimeOffset now) => new()
    {
        Fingerprint = signature.Fingerprint,
        Source = signature.Source == ErrorSource.Span ? ErrorGroupSource.Span : ErrorGroupSource.Event,
        Title = ErrorFingerprints.Cut(signature.Title, ErrorGroup.MaxTitleLength),
        Type = signature.Type is null ? null : ErrorFingerprints.Cut(signature.Type, ErrorGroup.MaxTypeLength),
        Culprit = signature.Culprit is null ? null : ErrorFingerprints.Cut(signature.Culprit, ErrorGroup.MaxCulpritLength),
        FirstSeenAt = firstSeen,
        CreatedAt = now,
        Status = ErrorGroupStatus.Unresolved,
    };

    private static TaskCompletionSource NewDrained() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A remembered group: when it was resolved (null when not), and the version of the read or status change that said so.
    private readonly record struct Known(DateTimeOffset? ResolvedAt, long Version);

    /// <summary>
    /// One occurrence of a group: the signature of the event or span it is (what a new row is made from; null if it
    /// doesn't match the stored fingerprint) and its time (<see cref="At"/>); once taken for writing, <see cref="First"/>
    /// and <see cref="At"/> span every occurrence of the group seen while it was queued.
    /// </summary>
    private sealed record Occurrence(string Fingerprint, DateTimeOffset At, ErrorSignature? Signature)
    {
        public DateTimeOffset First { get; init; } = At;
    }

    [LoggerMessage(LogLevel.Warning, "The error group queue is full; groups seen meanwhile are recorded with their next occurrence")]
    private partial void LogQueueFull();

    [LoggerMessage(LogLevel.Warning, "Reading error group status changes failed; they are read again at the next refresh")]
    private partial void LogRefreshFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Recording {Count} error group occurrences failed; they are retried with the next occurrences")]
    private partial void LogWriteFailed(Exception exception, int count);

    [LoggerMessage(LogLevel.Warning, "Adding {Count} error groups failed; they are retried with their next occurrences")]
    private partial void LogAddFailed(Exception exception, int count);

    [LoggerMessage(LogLevel.Information, "Error group {Fingerprint} ({Title}) regressed: it occurred again after it was resolved")]
    private partial void LogRegressed(string fingerprint, string title);
}
