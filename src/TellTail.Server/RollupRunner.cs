using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Data;
using TellTail.Data.Retention;
using TellTail.Data.Rollups;
using TellTail.Query;
using TellTail.Query.Rollups;

namespace TellTail.Server;

/// <summary>Rollup settings (<c>Rollups:*</c>).</summary>
public sealed class RollupOptions
{
    public const string SectionName = "Rollups";

    /// <summary>
    /// Builds rollups (on the cluster leader). Off: queries still read what was built; every node notes late events
    /// either way (<see cref="RollupLateEvents"/>), so they're built in once it's on again.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the leader builds the buckets that closed since its last pass.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long after a bucket ends it is built: events arriving later than this (stamped earlier) are late, and their
    /// buckets are built again. Between 1 minute and 1 day; the same on every node (each notes late events by its own).
    /// </summary>
    public TimeSpan Lag { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>One pass of <see cref="RollupRunner"/>: what it did.</summary>
/// <param name="Written">Ranges of buckets written (new, and built again for late events).</param>
/// <param name="Started">Rollups started (new, changed or rebuilt).</param>
/// <param name="Deleted">Rollups whose buckets were deleted (their definition was deleted, changed or rebuilt).</param>
/// <param name="LateHours">Hours with late events taken.</param>
/// <param name="Paused">Nothing done: an event migration's cutover paused building (<see cref="RollupRunner.PauseAsync"/>).</param>
public sealed record RollupPass(int Written, int Started, int Deleted, int LateHours, string? Error = null, bool Paused = false);

/// <summary>
/// Builds the rollups' buckets in the event store (<see cref="IRollupStore"/>), one pass at a time, on the leader
/// (<see cref="RollupJob"/>). Each pass, per definition:
/// <list type="bullet">
/// <item>a rollup the store doesn't have (new, or its query or interval changed, or rebuilt: a new data key), or has in
/// another layout, starts at the oldest stored event;</item>
/// <item>its watermark moves forward over the buckets that closed at least <see cref="RollupOptions.Lag"/> ago, a day of
/// buckets per write (empty stretches skipped), at most <see cref="MaxWritesPerPass"/> writes per pass so every
/// rollup moves;</item>
/// <item>buckets older than its retention are deleted (hourly).</item>
/// </list>
/// Then the hours with late events (<see cref="RollupLateEvents"/>) are built again in every rollup that has passed
/// them, at most <see cref="MaxLateHoursPerPass"/> of them a pass, and buckets of data keys no definition has (deleted,
/// changed or rebuilt) are deleted once no node can still read them (<see cref="OrphanGrace"/>).
/// </summary>
/// <remarks>
/// Every write is a whole range read from the events and replacing the range's buckets, so a pass that stops part-way
/// (a leader that failed over) and the next leader's pass that writes the same range again leave it written once, and a
/// watermark only moves past a range once it is written. Late events are built again only within the raw retention that
/// may apply to the rollup's events (<see cref="Horizon"/>): older buckets may hold events the store has since deleted,
/// which a rewrite would lose.
/// </remarks>
public sealed partial class RollupRunner(
    IRollupStore store, IServiceScopeFactory scopes, RollupCatalog catalog, IOptions<RollupOptions> options, IOptions<QueryLimitOptions> queryLimits,
    FailureText texts, TimeProvider time, ILogger<RollupRunner> logger)
{
    /// <summary>Writes one rollup gets per pass at most (each a day of buckets, or one bucket of a longer interval).</summary>
    public const int MaxWritesPerPass = 24;

    /// <summary>
    /// Hours with late events built again per pass at most (the ones noted first), each rollup's in at most one write per
    /// run of adjacent hours (a day of buckets at most).
    /// </summary>
    public const int MaxLateHoursPerPass = 48;

    /// <summary>
    /// How long a data key no definition has keeps its buckets: past every node's cached definitions and progress and a
    /// query that read them then (<see cref="QueryLimitOptions.Timeout"/>); at least 2 minutes.
    /// </summary>
    public TimeSpan OrphanGrace
    {
        get
        {
            var reads = RollupCatalog.DefinitionsMaxAge + RollupCatalog.ProgressMaxAge + queryLimits.Value.Timeout + TimeSpan.FromSeconds(30);
            return reads > TimeSpan.FromMinutes(2) ? reads : TimeSpan.FromMinutes(2);
        }
    }

    /// <summary>
    /// How long buckets restored from an event data snapshot are kept while no definition has their data key
    /// (<see cref="RollupProgress.Restored"/>, from the restore): the time to restore the metadata backup that defines
    /// them. Then they go as any other unused buckets.
    /// </summary>
    public static readonly TimeSpan RestoredKeep = TimeSpan.FromDays(30);

    internal static readonly TimeSpan RetentionMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan ExpireEvery = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, DateTimeOffset> _orphans = [];
    private readonly Dictionary<Guid, DateTimeOffset> _expired = [];
    private int _pauses;

    // The running pass's cancellation, which a pause cancels.
    private CancellationTokenSource? _pass;

    /// <summary>
    /// Stops building, for an event migration's cutover in this server (<see cref="StorageMigration"/>), which copies the
    /// buckets to ClickHouse: stops a pass running now (once the write in progress ends: a watermark only moves past a
    /// range written, and late-event notes are deleted only with the hours built) and waits for it, and until the returned
    /// handle is disposed every pass does nothing (<see cref="RollupPass.Paused"/>), so the buckets stay as copied and the
    /// late events noted meanwhile stay noted, for the builder on ClickHouse once the server restarts there.
    /// </summary>
    public async Task<IDisposable> PauseAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _pauses);
        try
        {
            try
            {
                Volatile.Read(ref _pass)?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ended meanwhile.
            }

            await _gate.WaitAsync(cancellationToken);
        }
        catch
        {
            Interlocked.Decrement(ref _pauses);
            throw;
        }

        _gate.Release();
        return new Resume(this);
    }

    /// <summary>
    /// Takes into the server's record what a snapshot restored here carried of how far retention may have deleted its
    /// events (<see cref="RestoredRetention.AdoptAsync"/>): each pass does first.
    /// </summary>
    public Task<bool> AdoptRestoredRetentionAsync(CancellationToken cancellationToken = default) =>
        RestoredRetention.AdoptAsync(scopes, store, cancellationToken);

    /// <summary>One pass as of <paramref name="now"/> (the clock when null).</summary>
    public async Task<RollupPass> RunAsync(DateTimeOffset? now = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Published before the pauses are read (a full fence), so a pause either finds this pass to stop or is seen by it.
        Interlocked.Exchange(ref _pass, pass);
        try
        {
            if (Volatile.Read(ref _pauses) > 0)
            {
                return new RollupPass(0, 0, 0, 0, Paused: true);
            }

            return await PassAsync(now ?? time.GetUtcNow(), pass.Token);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested && pass.IsCancellationRequested)
        {
            // Stopped by a pause.
            return new RollupPass(0, 0, 0, 0, Paused: true);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(ex);
            return new RollupPass(0, 0, 0, 0, texts.Of(ex));
        }
        finally
        {
            Interlocked.Exchange(ref _pass, null);
            catalog.ProgressChanged();
            _gate.Release();
        }
    }

    private async Task<RollupPass> PassAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The pass's time, moved on as it runs (a pass catching up can take a while).
        var passStart = time.GetTimestamp();
        DateTimeOffset Clock() => now + time.GetElapsedTime(passStart);

        // First: how far the retention of the server a snapshot restored here came from may have deleted its events, so no
        // late event is built into the buckets restored with them before it. Failing, only late events wait for it.
        string? error = null;
        var adopted = true;
        try
        {
            await AdoptRestoredRetentionAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogRestoredRetentionFailed(ex);
            (adopted, error) = (false, $"Retention restored from a snapshot: {texts.Of(ex)}");
        }

        List<RollupEntry> definitions;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            definitions = [.. (await db.Rollups.AsNoTracking().ToListAsync(cancellationToken)).OrderBy(r => r.Id).Select(RollupCatalog.Entry)];
        }

        var progress = await store.ListRollupsAsync(cancellationToken);
        int written = 0, started = 0, deleted = 0;
        var failures = new Dictionary<Guid, string>();
        var target = RollupPlanner.AlignDown(now - options.Value.Lag, TimeSpan.FromMinutes(1));
        foreach (var entry in definitions)
        {
            try
            {
                if (progress.GetValueOrDefault(entry.Definition.DataKey) is { Restored: not null })
                {
                    // Restored from a snapshot, and defined here (even by a query this version can't build): built on
                    // from where the snapshot left it (in another layout, started again below), and kept or deleted as
                    // any other from now on.
                    await store.AdoptRollupAsync(entry.Definition.DataKey, cancellationToken);
                }

                if (entry.Shape is null)
                {
                    continue;
                }

                var (writes, start) = await BuildAsync(entry, progress.GetValueOrDefault(entry.Definition.DataKey), target, now, cancellationToken);
                written += writes;
                started += start ? 1 : 0;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The others still move.
                LogBuildFailed(ex, entry.Definition.Name);
                failures[entry.Definition.DataKey] = texts.Of(ex);
            }
        }

        // Each step on its own: one failing doesn't hold up the next.
        // Not before the retention a snapshot restored here carried is taken in: the hours' notes wait for the next pass.
        var late = (Written: 0, Hours: 0);
        if (adopted)
        {
            try
            {
                // As built now (a write that failed part-way still moved the watermark past what it wrote).
                progress = await store.ListRollupsAsync(cancellationToken);
                late = await RebuildLateAsync(definitions, progress, Clock, failures, cancellationToken);
                written += late.Written;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The hours' notes are kept: the next pass tries them again.
                LogLateFailed(ex);
                error = $"Late events: {texts.Of(ex)}";
            }
        }

        // Buckets of data keys no definition has, once every node has read the definitions since; restored ones (from a
        // snapshot) once the metadata that defines them has had time to be restored too.
        var keys = definitions.Select(d => d.Definition.DataKey).ToHashSet();
        try
        {
            foreach (var orphan in progress.Where(p => !keys.Contains(p.Key) && !(p.Value.Restored is { } restored && now - restored < RestoredKeep)).Select(p => p.Key))
            {
                var seen = _orphans.TryGetValue(orphan, out var at) ? at : _orphans[orphan] = now;
                if (now - seen >= OrphanGrace)
                {
                    await store.DeleteRollupAsync(orphan, cancellationToken);
                    _orphans.Remove(orphan);
                    deleted++;
                    LogDeleted(orphan);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(ex);
            error ??= $"Deleting unused buckets: {texts.Of(ex)}";
        }

        await RecordErrorsAsync(definitions, failures, cancellationToken);
        if (definitions.FirstOrDefault(d => failures.ContainsKey(d.Definition.DataKey)) is { } failed)
        {
            error = $"{failed.Definition.Name}: {failures[failed.Definition.DataKey]}" + (error is null ? "" : $"; {error}");
        }

        foreach (var gone in _orphans.Keys.Where(k => !progress.ContainsKey(k) || keys.Contains(k)).ToList())
        {
            _orphans.Remove(gone);
        }

        foreach (var gone in _expired.Keys.Where(k => !keys.Contains(k)).ToList())
        {
            _expired.Remove(gone);
        }

        return new RollupPass(written, started, deleted, late.Hours, error);
    }

    // One rollup's pass: started if the store doesn't have it (in this layout), moved forward to the buckets closed by
    // target, and its expired buckets deleted.
    private async Task<(int Written, bool Started)> BuildAsync(
        RollupEntry entry, RollupProgress? built, DateTimeOffset target, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var shape = entry.Shape!;
        var key = entry.Definition.DataKey;
        var until = RollupPlanner.AlignDown(target, shape.Interval);
        var expiry = Expiry(entry.Definition, shape, now);
        var started = false;
        if (built is null || built.Signature != shape.Signature)
        {
            // From the oldest event (or where it builds to, with none older), so it covers every bucket before its
            // watermark; an event committed later before that is late, so noted (RollupLateEvents). One kept for some
            // days starts where its retention leaves it (or where it builds to, kept for less than that), its floor
            // there (the events answer before, even once it's kept longer), rather than building buckets only to delete
            // them.
            var kept = expiry is { } e ? (e < until ? e : until) : (DateTimeOffset?)null;
            var first = await store.FirstEventAsync(kept, cancellationToken);
            var start = RollupPlanner.AlignDown(first is { } f && f < until ? f : until, shape.Interval);
            await store.StartRollupAsync(key, shape.Signature, start, kept, cancellationToken);
            built = new RollupProgress(start, shape.Signature, kept);
            started = true;
            LogStarted(entry.Definition.Name, start);
        }

        var watermark = built.Watermark;
        if (expiry is { } expired && watermark < expired && watermark < until)
        {
            // Behind its retention (the leader was away, or it fell behind): the buckets to there would only be deleted.
            // Expired first, so they're never read as built, then skipped.
            await store.ExpireRollupAsync(key, expired, cancellationToken);
            _expired[key] = now;
            var skipTo = expired < until ? expired : until;
            await store.AdvanceRollupAsync(key, watermark, skipTo, cancellationToken);
            watermark = skipTo;
        }

        var written = 0;
        var chunk = shape.Interval * Math.Max(1, (long)(TimeSpan.FromDays(1) / shape.Interval));
        for (var writes = 0; watermark < until && writes < MaxWritesPerPass; writes++)
        {
            var end = watermark + chunk < until ? watermark + chunk : until;
            if (until - watermark > chunk)
            {
                // Catching up: skip a stretch without events in one step.
                var next = await store.FirstEventAsync(watermark, cancellationToken);
                var skipTo = next is { } n ? RollupPlanner.AlignDown(n, shape.Interval) : until;
                if (skipTo > watermark)
                {
                    skipTo = skipTo < until ? skipTo : until;
                    await store.AdvanceRollupAsync(key, watermark, skipTo, cancellationToken);
                    watermark = skipTo;
                    continue;
                }
            }

            await store.WriteRollupAsync(new RollupWrite(key, shape, watermark, end, Advance: true), cancellationToken);
            watermark = end;
            written++;
        }

        if (expiry is { } before && (!_expired.TryGetValue(key, out var last) || now - last >= ExpireEvery))
        {
            await store.ExpireRollupAsync(key, before, cancellationToken);
            _expired[key] = now;
        }

        return (written, started);
    }

    // The first bucket a rollup keeps (null: all): an hour before what queries read (RollupPlanner.Cutoff), for clocks a
    // little apart and queries as of a little earlier.
    private static DateTimeOffset? Expiry(RollupDefinition definition, RollupShape shape, DateTimeOffset now) =>
        definition.RetainDays is { } days ? RollupPlanner.AlignDown(now - TimeSpan.FromDays(days) - RetentionMargin, shape.Interval) : null;

    // Builds again, in each rollup that has built past them, the first hours late events were noted in (within the raw
    // retention that may have applied to its events, now or before: Horizon, as of each write), then deletes the notes of
    // those hours taken.
    // A note with a data key is for that rollup alone: one whose writes fail gets its hours from the range that failed
    // noted again so (behind the hours noted since), tried again next pass, so no other rollup's hours wait on it.
    private async Task<(int Written, int Hours)> RebuildLateAsync(
        List<RollupEntry> definitions, IReadOnlyDictionary<Guid, RollupProgress> progress, Func<DateTimeOffset> clock,
        Dictionary<Guid, string> failures, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<RetentionSettingsService>();
        (RetentionSettings Settings, RetentionFilters Filters)? parsed = null;

        // Read again before each write: a policy shortened (and run) since the pass started, or since the last write, may
        // have deleted events the write would otherwise drop from buckets that count them.
        async Task<DateTimeOffset?> HorizonAsync(Predicate? where, DateTimeOffset? floor, DateTimeOffset started)
        {
            var retention = await settings.GetAsync(cancellationToken);
            if (parsed is not { } p || !p.Settings.EventRules.SequenceEqual(retention.EventRules) || !p.Settings.DeletedBefore.SequenceEqual(retention.DeletedBefore))
            {
                parsed = (retention, RuleFilters(retention));
            }

            return Later(Horizon(retention, parsed.Value.Filters, where, clock(), started), floor);
        }

        var built = definitions
            .Where(e => e.Shape is { } shape && progress.TryGetValue(e.Definition.DataKey, out var p) && p.Signature == shape.Signature)
            .ToList();
        // Buckets restored from a snapshot that no definition has yet (waiting for the metadata restore that defines
        // them, which builds them on): the hours noted meanwhile are kept for them.
        var defined = definitions.Select(d => d.Definition.DataKey).ToHashSet();
        var waiting = progress.Where(p => p.Value.Restored is not null && !defined.Contains(p.Key)).ToList();
        if (built.Count == 0)
        {
            // Nothing built to build again: a rollup started later reads every stored event.
            if (waiting.Count == 0)
            {
                await db.RollupLateHours.ExecuteDeleteAsync(cancellationToken);
            }

            return (0, 0);
        }

        // The hours noted first (each once, however many nodes or saves noted it), and every note of them read now.
        var hours = await db.RollupLateHours.GroupBy(h => h.Hour).Select(g => new { Hour = g.Key, First = g.Min(h => h.Queued ?? h.Id) })
            .OrderBy(h => h.First).Take(MaxLateHoursPerPass).Select(h => h.Hour).ToListAsync(cancellationToken);
        if (hours.Count == 0)
        {
            return (0, 0);
        }

        var notes = await db.RollupLateHours.Where(h => hours.Contains(h.Hour)).Select(h => new { h.Id, h.Hour, h.DataKey, h.FromTicks }).ToListAsync(cancellationToken);
        var written = 0;
        var again = new List<RollupLateHour>();
        foreach (var entry in built)
        {
            var key = entry.Definition.DataKey;
            var shape = entry.Shape!;
            var (watermark, floor) = (progress[key].Watermark, progress[key].Floor);
            // Each hour from its earliest late event (of the notes for every rollup or for this one).
            var own = notes.Where(n => n.DataKey is null || n.DataKey == key).GroupBy(n => n.Hour)
                .Select(g => (Hour: g.Key, FromTicks: g.Min(n => n.FromTicks))).OrderBy(h => h.Hour).ToList();

            // Each hour as whole buckets, from its earliest late event's, below the watermark (an event at or past it
            // isn't late for this rollup), joined where they meet.
            var ranges = new List<(DateTimeOffset From, DateTimeOffset To)>();
            foreach (var (hour, fromTicks) in own)
            {
                var hourStart = RollupLateEvents.HourStart(hour);
                var from = RollupPlanner.AlignDown(hourStart + TimeSpan.FromTicks(Math.Clamp(fromTicks, 0, TimeSpan.TicksPerHour - 1)), shape.Interval);
                var to = RollupPlanner.AlignUp(hourStart + TimeSpan.FromHours(1), shape.Interval);
                to = to < watermark ? to : watermark;
                if (from >= to)
                {
                    continue;
                }

                if (ranges.Count > 0 && ranges[^1].To >= from)
                {
                    ranges[^1] = (ranges[^1].From, to > ranges[^1].To ? to : ranges[^1].To);
                }
                else
                {
                    ranges.Add((from, to));
                }
            }

            // A day of buckets a write at most, as the forward build.
            var chunk = shape.Interval * Math.Max(1, (long)(TimeSpan.FromDays(1) / shape.Interval));
            var writing = DateTimeOffset.MinValue;
            try
            {
                foreach (var (from, to) in ranges)
                {
                    for (var at = from; at < to;)
                    {
                        // Only buckets from the horizon on (whole ones).
                        if (await HorizonAsync(shape.Where, floor, entry.Definition.DataKeyAt) is { } horizon && at < RollupPlanner.AlignUp(horizon, shape.Interval))
                        {
                            at = RollupPlanner.AlignUp(horizon, shape.Interval);
                            if (at >= to)
                            {
                                break;
                            }
                        }

                        writing = at;
                        var until = to - at > chunk ? at + chunk : to;
                        await store.WriteRollupAsync(new RollupWrite(key, shape, at, until, Advance: false), cancellationToken);
                        written++;
                        at = until;
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Tried again next pass, within the horizon then (never past what retention may have deleted since).
                LogBuildFailed(ex, entry.Definition.Name);
                failures.TryAdd(key, texts.Of(ex));
                // From where the failed write started, in the hours it reached (the buckets before were written).
                again.AddRange(own.Where(h => RollupLateEvents.HourStart(h.Hour) + TimeSpan.FromHours(1) > writing).Select(h => new RollupLateHour
                {
                    Hour = h.Hour,
                    DataKey = key,
                    FromTicks = Math.Max(h.FromTicks, (writing - RollupLateEvents.HourStart(h.Hour)).Ticks),
                }));
            }
        }

        // Each waiting restored rollup gets the hours taken that it has built past, noted for it alone behind the rest (as a
        // failing rollup's), until a definition claims it or its buckets go.
        foreach (var (key, restored) in waiting)
        {
            again.AddRange(notes.Where(n => n.DataKey is null || n.DataKey == key).GroupBy(n => n.Hour)
                .Where(g => RollupLateEvents.HourStart(g.Key) < restored.Watermark)
                .Select(g => new RollupLateHour { Hour = g.Key, DataKey = key, FromTicks = g.Min(n => n.FromTicks) }));
        }

        // The notes taken go and those to try again come at once: if this fails, every note is kept for the next pass.
        var ids = notes.Select(n => n.Id).ToList();
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Database.WaitForTransactionLockAsync(RollupLateEvents.QueueLockKey, cancellationToken);
            await db.RollupLateHours.Where(h => ids.Contains(h.Id)).ExecuteDeleteAsync(cancellationToken);
            // An hour noted again while this pass built it (its notes replaced, keeping their turn) waits at the back now:
            // else hours noted every pass would keep the front, and those after them would wait for good.
            await db.RollupLateHours.Where(h => hours.Contains(h.Hour) && h.Queued != null)
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.Queued, (long?)null), cancellationToken);
            db.RollupLateHours.AddRange(again);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        LogLate(hours.Count, written);
        return (written, hours.Count);
    }

    // Each rollup's build error as of this pass (null: none) onto its definition, when it changed, and only while the
    // definition still has that data key (an edit meanwhile starts it over, without one).
    private async Task RecordErrorsAsync(List<RollupEntry> definitions, Dictionary<Guid, string> failures, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            foreach (var entry in definitions.Where(e => e.Shape is not null))
            {
                var (id, key) = (entry.Definition.Id, entry.Definition.DataKey);
                var error = failures.TryGetValue(key, out var message)
                    ? message.Length > RollupDefinition.MaxBuildErrorLength ? message[..RollupDefinition.MaxBuildErrorLength] : message
                    : null;
                if (entry.Definition.BuildError != error)
                {
                    await db.Rollups.Where(r => r.Id == id && r.DataKey == key)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.BuildError, error), cancellationToken);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Shown again by the next pass.
            LogFailed(ex);
        }
    }

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>
    /// The oldest time a late event is built into a rollup of <paramref name="where"/> from: within the events' retention
    /// and every retention rule that may hold its events (less an hour), and past what earlier policies may have deleted
    /// (<see cref="RetentionSettings.DeletedBefore"/>), so a rewrite never drops events retention deleted; null when they
    /// are kept for good and always were. A rule (or an earlier one) is left out only when its filter and
    /// <paramref name="where"/> can't both hold (<see cref="PredicateOverlap.Disjoint"/>, such as
    /// <c>@Service = 'debug'</c> and <c>@Service = 'payments'</c>), and an earlier one also when it settled an hour or
    /// more before <paramref name="started"/> (when the rollup's data key was given, for clocks a little apart): no
    /// bucket of it was built before retention stopped deleting by that policy, so none counts what it deleted.
    /// </summary>
    public static DateTimeOffset? Horizon(RetentionSettings retention, Predicate? where, DateTimeOffset now, DateTimeOffset? started = null) =>
        Horizon(retention, RuleFilters(retention), where, now, started);

    private static DateTimeOffset? Horizon(RetentionSettings retention, RetentionFilters filters, Predicate? where, DateTimeOffset now, DateTimeOffset? started)
    {
        var days = retention.EventRules.Where((_, i) => !PredicateOverlap.Disjoint(filters.Rules[i], where)).Select(r => r.Days)
            .Concat(retention.EventsDays is { } d ? [d] : []).ToList();
        var horizon = days.Count == 0 ? (DateTimeOffset?)null : now - TimeSpan.FromDays(days.Min()) + RetentionMargin;
        for (var i = 0; i < retention.DeletedBefore.Count; i++)
        {
            var boundary = retention.DeletedBefore[i];
            if (boundary.Settled is { } settled && started is { } start && settled + RetentionMargin <= start)
            {
                continue;
            }

            if (boundary.Filter is null || !PredicateOverlap.Disjoint(filters.DeletedBefore[i], where))
            {
                horizon = Later(horizon, boundary.BeforeAt(now) + RetentionMargin);
            }
        }

        return horizon;
    }

    // Each event rule's filter, and each earlier one's, parsed (null: one that doesn't parse, taken to hold for any event).
    private sealed record RetentionFilters(List<Predicate?> Rules, List<Predicate?> DeletedBefore);

    private static RetentionFilters RuleFilters(RetentionSettings retention) =>
        new([.. retention.EventRules.Select(r => Filter(r.Filter))], [.. retention.DeletedBefore.Select(b => b.Filter is null ? null : Filter(b.Filter))]);

    private static Predicate? Filter(string text)
    {
        try
        {
            return TqlParser.Parse(text);
        }
        catch (TqlException)
        {
            return null;
        }
    }

    private sealed class Resume(RollupRunner runner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref runner._pauses);
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Rollup {Rollup} started; built from {Start}")]
    private partial void LogStarted(string rollup, DateTimeOffset start);

    [LoggerMessage(LogLevel.Information, "Deleted the buckets of rollup data key {Key}: no rollup uses it")]
    private partial void LogDeleted(Guid key);

    [LoggerMessage(LogLevel.Information, "Rollups: {Hours} hours with late events, {Written} ranges built again")]
    private partial void LogLate(int hours, int written);

    [LoggerMessage(LogLevel.Error, "Rollup pass failed")]
    private partial void LogFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Building rollup {Rollup} failed; the next pass tries again")]
    private partial void LogBuildFailed(Exception exception, string rollup);

    [LoggerMessage(LogLevel.Error, "Building late events into rollups failed; the next pass tries again")]
    private partial void LogLateFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Taking in how far retention may have deleted the events a snapshot restored here failed; late events wait for the next pass")]
    private partial void LogRestoredRetentionFailed(Exception exception);

}

/// <summary>
/// Runs <see cref="RollupRunner"/> every <see cref="RollupOptions.Interval"/> (the first after one interval) while this
/// node leads (<see cref="ILeaderElection"/>); a node that loses leadership stops mid-pass. Off when
/// <see cref="RollupOptions.Enabled"/> is false.
/// </summary>
public sealed class RollupJob(RollupRunner runner, ILeaderElection leadership, IOptions<RollupOptions> options, TimeProvider time) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.Value.Interval, time);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            await runner.RunAsync(cancellationToken: cancellationToken);
        }
    }
}

/// <summary>
/// Notes, on every node, the hours of events committed late: stamped more than half of <see cref="RollupOptions.Lag"/>
/// before they were committed, so a rollup may have been built past them. On whatever <see cref="RollupOptions.Enabled"/>
/// says (an ingest-only node, or rollups off for a while: the hours are built again once the leader builds). Off the
/// ingest path (noted just after the ingest is acknowledged: <see cref="BatchWriter"/> runs its listeners then): the
/// hours, each with where in it its earliest late event is, are kept in memory and saved (<see cref="RollupLateHour"/>)
/// every <see cref="FlushInterval"/> (<see cref="RollupLateEventsSaver"/>) for the leader's runner, which builds them
/// again from there. A node that stops between a commit and the next save loses those notes
/// (rebuild the rollup to count such events).
/// </summary>
public sealed partial class RollupLateEvents(IServiceScopeFactory scopes, IOptions<RollupOptions> options, TimeProvider time, ILogger<RollupLateEvents> logger)
    : ICommittedEventsListener
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The Postgres advisory lock a save and the leader's deletes of the notes it built take in turn: else a save could
    /// read a note the leader is deleting, and its replacement, unseen by the leader, would keep the note's turn.
    /// </summary>
    internal const long QueueLockKey = 0x5454_4C45_4144_000A;

    /// <summary>Hours held at most between saves; more are dropped (and logged).</summary>
    public const int MaxPending = 100_000;

    // Each hour noted, with its earliest late event's ticks into it. Taken whole by a save (under the lock), so an hour
    // noted while a save runs is saved by the next one.
    private readonly Lock _lock = new();
    private Dictionary<long, long> _pending = [];
    private long _dropped;

    public void OnCommitted(IReadOnlyList<LogEvent> events)
    {
        var late = time.GetUtcNow() - options.Value.Lag / 2;
        lock (_lock)
        {
            foreach (var e in events)
            {
                if (e.Timestamp < late)
                {
                    Note(_pending, HourOf(e.Timestamp), (e.Timestamp - HourStart(HourOf(e.Timestamp))).Ticks);
                }
            }
        }
    }

    // Under the lock.
    private void Note(Dictionary<long, long> pending, long hour, long fromTicks)
    {
        if (pending.TryGetValue(hour, out var noted))
        {
            pending[hour] = Math.Min(noted, fromTicks);
        }
        else if (pending.Count >= MaxPending)
        {
            _dropped++;
        }
        else
        {
            pending[hour] = fromTicks;
        }
    }

    /// <summary>
    /// The hour holding <paramref name="time"/>, as whole hours since the Unix epoch (in ticks: a double's hours would
    /// round a time just before an hour's end up into the next).
    /// </summary>
    public static long HourOf(DateTimeOffset time)
    {
        var ticks = time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        var hour = ticks / TimeSpan.TicksPerHour;
        return ticks % TimeSpan.TicksPerHour < 0 ? hour - 1 : hour;
    }

    /// <summary>The start of hour <paramref name="hour"/> (<see cref="HourOf"/>).</summary>
    public static DateTimeOffset HourStart(long hour) => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(hour * TimeSpan.TicksPerHour);

    /// <summary>
    /// Saves the hours noted so far (<see cref="RollupLateEventsSaver"/> does every <see cref="FlushInterval"/>), each with
    /// the hour's notes saved before, which it replaces, in one transaction: an hour noted again and again is one note (from
    /// the earliest of them), however long the leader takes to build it.
    /// </summary>
    /// <remarks>
    /// The leader deletes the notes it read once it has built their hours, so it can only delete one of these after
    /// reading it; one it is building meanwhile is built again next pass (a note deleted here is replaced by one committed
    /// with it, from no later in the hour).
    /// </remarks>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        Dictionary<long, long> hours;
        long dropped;
        lock (_lock)
        {
            (hours, _pending) = (_pending, []);
            (dropped, _dropped) = (_dropped, 0);
        }

        if (dropped > 0)
        {
            LogDropped(dropped);
        }

        if (hours.Count == 0)
        {
            return;
        }

        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.WaitForTransactionLockAsync(QueueLockKey, cancellationToken);
            var noted = hours.Keys.ToList();
            var earlier = await db.RollupLateHours.Where(h => h.DataKey == null && noted.Contains(h.Hour))
                .Select(h => new { h.Id, h.Hour, h.FromTicks, Queued = h.Queued ?? h.Id }).ToListAsync(cancellationToken);
            var notes = hours.ToDictionary(h => h.Key, h => new RollupLateHour { Hour = h.Key, FromTicks = h.Value });
            foreach (var note in earlier)
            {
                // From the earliest late event, in the earliest place in the queue.
                var replacing = notes[note.Hour];
                replacing.FromTicks = Math.Min(replacing.FromTicks, note.FromTicks);
                replacing.Queued = replacing.Queued is { } place && place < note.Queued ? place : note.Queued;
            }

            db.RollupLateHours.AddRange(notes.Values);
            await db.SaveChangesAsync(cancellationToken);
            if (earlier.Count > 0)
            {
                var replaced = earlier.Select(h => h.Id).ToList();
                await db.RollupLateHours.Where(h => replaced.Contains(h.Id)).ExecuteDeleteAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            // Kept for the next save (with those noted meanwhile).
            lock (_lock)
            {
                foreach (var (hour, fromTicks) in hours)
                {
                    Note(_pending, hour, fromTicks);
                }
            }

            throw;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Dropped {Count} hours of late events for rollups (too many waiting to be saved); rebuild rollups to count them")]
    private partial void LogDropped(long count);
}

/// <summary>Saves the late events' hours (<see cref="RollupLateEvents"/>) every <see cref="RollupLateEvents.FlushInterval"/>, and on the way down.</summary>
public sealed partial class RollupLateEventsSaver(RollupLateEvents late, TimeProvider time, ILogger<RollupLateEventsSaver> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RollupLateEvents.FlushInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await late.FlushAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Kept for the next save.
                    LogFailed(ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        // What was noted since the last save.
        try
        {
            using var last = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await late.FlushAsync(last.Token);
        }
        catch (Exception ex)
        {
            LogFailed(ex);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Saving the hours of late events for rollups failed; retrying")]
    private partial void LogFailed(Exception exception);
}

public static class RollupServices
{
    /// <summary>Rollups: definitions, the planner queries ask, the leader's runner and every node's late-event notes.</summary>
    public static IHostApplicationBuilder AddRollups(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<RollupOptions>()
            .BindConfiguration(RollupOptions.SectionName)
            .Validate(o => o.Interval >= TimeSpan.FromSeconds(1) && o.Interval <= TimeSpan.FromDays(1), "Rollups: Interval must be between 1 second and 1 day.")
            .Validate(o => o.Lag >= TimeSpan.FromMinutes(1) && o.Lag <= TimeSpan.FromDays(1), "Rollups: Lag must be between 1 minute and 1 day.")
            .ValidateOnStart();
        builder.Services.AddScoped<RollupService>();
        builder.Services.AddSingleton<RollupCatalog>();
        builder.Services.AddSingleton<RollupPlanner>();
        builder.Services.AddSingleton<RollupRunner>();
        builder.Services.AddHostedService<RollupJob>();
        builder.Services.AddSingleton<RollupLateEvents>();
        builder.Services.AddHostedService<RollupLateEventsSaver>();
        builder.Services.AddSingleton<ICommittedEventsListener>(sp => sp.GetRequiredService<RollupLateEvents>());
        return builder;
    }
}
