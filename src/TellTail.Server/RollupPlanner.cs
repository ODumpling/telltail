using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Data;
using TellTail.Data.Rollups;
using TellTail.Query;
using TellTail.Query.Rollups;

namespace TellTail.Server;

/// <summary>A rollup definition as queries and the runner use it: parsed, or why it no longer parses.</summary>
public sealed record RollupEntry(RollupDefinition Definition, RollupShape? Shape, string? Error);

/// <summary>
/// What this node knows of the rollups: their definitions (read again every <see cref="DefinitionsMaxAge"/>, and at once
/// after a change on this node) and how far the store has built each (every <see cref="ProgressMaxAge"/>, and at once
/// after a pass of this node's runner). Either may be a little behind: a definition changed on another node is still
/// read under its old data key for up to <see cref="DefinitionsMaxAge"/> (the runner deletes old buckets only well after
/// that, <see cref="RollupRunner.OrphanGrace"/>), and a watermark behind the store's only reads more events.
/// </summary>
public sealed class RollupCatalog(IServiceScopeFactory scopes, IRollupStore store, TimeProvider time)
{
    public static readonly TimeSpan DefinitionsMaxAge = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ProgressMaxAge = TimeSpan.FromSeconds(10);

    private volatile Cached<IReadOnlyList<RollupEntry>>? _definitions;
    private volatile Cached<IReadOnlyDictionary<Guid, RollupProgress>>? _progress;

    /// <summary>Reads the definitions (and progress) again on next use: one changed on this node.</summary>
    public void Invalidate()
    {
        _definitions = null;
        _progress = null;
    }

    /// <summary>Reads the progress again on next use: this node's runner moved it.</summary>
    public void ProgressChanged() => _progress = null;

    public async Task<IReadOnlyList<RollupEntry>> DefinitionsAsync(CancellationToken cancellationToken)
    {
        if (_definitions is { } cached && time.GetUtcNow() - cached.At < DefinitionsMaxAge)
        {
            return cached.Value;
        }

        var at = time.GetUtcNow();
        using var scope = scopes.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Rollups.AsNoTracking().ToListAsync(cancellationToken);
        IReadOnlyList<RollupEntry> entries = [.. rows.OrderBy(r => r.Id).Select(Entry)];
        _definitions = new(at, entries);
        return entries;
    }

    public async Task<IReadOnlyDictionary<Guid, RollupProgress>> ProgressAsync(CancellationToken cancellationToken)
    {
        if (_progress is { } cached && time.GetUtcNow() - cached.At < ProgressMaxAge)
        {
            return cached.Value;
        }

        var at = time.GetUtcNow();
        var progress = await store.ListRollupsAsync(cancellationToken);
        _progress = new(at, progress);
        return progress;
    }

    /// <summary>A definition, parsed.</summary>
    public static RollupEntry Entry(RollupDefinition rollup)
    {
        var (shape, error) = RollupService.Parse(rollup);
        return new RollupEntry(rollup, shape, error);
    }

    private sealed record Cached<T>(DateTimeOffset At, T Value);
}

/// <summary>
/// Answers a <c>select</c> query (or a piped one that asks what one does, <see cref="RollupMatcher.Selected"/>) from a
/// rollup when one matches it (<see cref="RollupMatcher"/>) and has built some of
/// its range: the buckets the rollup has (whole buckets inside the range, before its watermark, not expired), plus the
/// events in the rest of the range, aggregated the same way. While retention has deleted none of the events, that is the
/// result the events give (sums and averages up to floating-point rounding; late events once they are built in). Of
/// several rollups that match, the one that counted the most events over the range answers: each holds some of the events
/// there ever were (retention may have deleted some before one was started, or late ones been left out of another), so
/// that one misses the fewest. Buckets before a rollup's floor (expired) are never read.
/// </summary>
/// <remarks>
/// Only <c>POST /api/query</c> (the Events chart, dashboard panels, the CLI) and scheduled reports ask, and only for a query with a range
/// start, or over all time from a rollup that keeps its buckets for good. Other piped queries, metric queries, alert rules
/// and the event list always read the events. A rollup keeps buckets of events the store has since deleted (its own retention is
/// separate): over such times the result counts what was stored then.
/// </remarks>
public sealed partial class RollupPlanner(
    RollupCatalog catalog, IRollupStore store, StoreReads reads, IOptions<QueryLimitOptions> limits, TimeProvider time,
    ILogger<RollupPlanner> logger)
{
    // The most rollups whose events are counted to choose one (those covering the most of the range).
    private const int MaxCompared = 5;

    // What a rollup may leave to the events, of what another covers, and still be counted over all of it at once: a partial
    // day at each end (a day is the longest interval).
    private static readonly TimeSpan MaxBehind = TimeSpan.FromDays(2);

    // Retention is in whole days, so events of the last day are all there still.
    private static readonly TimeSpan Recent = TimeSpan.FromDays(1);

    // How many times the events of the best another must hold, over what it has, to be counted over all it leaves to the
    // events: not for a late event or two.
    private const double Fuller = 1.01;

    // The share of Query:Timeout choosing may take: the rest is for the query itself.
    private const int ChoosingShare = 4;

    private static readonly AggregateQuery CountQuery = TqlParser.ParseAggregate("select count(*)");

    // The events as stored: what is read of them and of the rollups alike is the query, with the caller's policies in it.
    private readonly IEventQuery events = reads.Events;

    /// <summary>
    /// The query's result from a rollup, or null when none can answer it (read the events instead). A rollup counts every
    /// event, so one answers a caller under access policies (<paramref name="access"/>, #181) only as it would the query
    /// with their filter in its <c>where</c>: where it keeps what that reads.
    /// </summary>
    public async Task<AggregateResult?> TryAggregateAsync(EventAggregation aggregation, AccessScope access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregation);
        ArgumentNullException.ThrowIfNull(access);
        // A piped query only when it asks what a select does (RollupMatcher.Selected), with any stages after its stats.
        if (aggregation.Ranges is not null || (aggregation.Query.Pipeline is not null && RollupMatcher.Selected(aggregation.Query) is null))
        {
            return null;
        }

        if (access.IsRestricted)
        {
            // As the scoped reads do (ScopedEventQuery).
            access.Demand(AccessNeed.Scoped);
            access.CheckReads(aggregation.Query);
            aggregation = aggregation with { Query = aggregation.Query.WithEventFilter(access.RestrictEvents) };
        }

        string? name = null;
        try
        {
            // Read as the caller's own (RestrictedReads): the rollup's parts left to the events read archived segments as theirs.
            using var restricted = RestrictedReads.EnterFor(access);
            return await AggregateAsync(aggregation, n => name = n, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not (OperationCanceledException or QueryTimeoutException or QueryTooLargeException))
        {
            // Read the events instead: a rollup only ever saves time. Not past a query limit: reading every event would
            // go past it again, later.
            LogFailed(ex, name ?? "(choosing one)");
            return null;
        }
    }

    private async Task<AggregateResult?> AggregateAsync(EventAggregation aggregation, Action<string> choosing, CancellationToken cancellationToken)
    {
        // All of choosing, also reading what rollups there are and how far each is, where that isn't cached.
        using var budget = new Budget(limits.Value.Timeout / ChoosingShare, cancellationToken);
        IReadOnlyList<RollupEntry> definitions;
        IReadOnlyDictionary<Guid, RollupProgress> progress;
        try
        {
            definitions = await catalog.DefinitionsAsync(budget.Token);
            if (definitions.Count == 0)
            {
                return null;
            }

            progress = await catalog.ProgressAsync(budget.Token);
        }
        catch (Exception) when (budget.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogNoneRead();
            return null;
        }

        // The query's now() may be earlier than the clock: a scheduled report's is the time it was due. What the store still
        // keeps goes by the clock.
        var clock = time.GetUtcNow();
        var now = aggregation.Now ?? clock;

        // A piped query matches as the select it asks what (its match is that select's), worked out once.
        var matched = aggregation.Query.Pipeline is null ? aggregation.Query : RollupMatcher.Selected(aggregation.Query);
        if (matched is null)
        {
            return null;
        }

        var candidates = new List<Candidate>();
        foreach (var entry in definitions)
        {
            if (entry.Shape is { } shape
                && progress.TryGetValue(entry.Definition.DataKey, out var built) && built.Signature == shape.Signature
                && RollupMatcher.Match(matched, shape) is { } match
                && Coverage(aggregation.From, aggregation.To, built.Watermark, shape.Interval, Later(Cutoff(entry.Definition, now, clock), built.Floor)) is { } covered)
            {
                candidates.Add(new Candidate(entry, match, covered.From, covered.To));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var chosen = candidates.Count == 1 ? candidates[0] : await ChooseAsync(aggregation, candidates, now > clock ? now : clock, choosing, budget, cancellationToken);
        choosing(chosen.Entry.Definition.Name);
        var result = await store.AggregateRollupAsync(Read(aggregation, chosen), cancellationToken);
        return result with { Rollup = new RollupUse(chosen.Entry.Definition.Id, chosen.Entry.Definition.Name, chosen.From, chosen.To) };
    }

    // The rollup that counted the most events of the query's filter, over what any of them covers (the events are the same
    // for all outside it); of those that counted as many, the one covering the most of the range, then the longest interval
    // (fewer rows), then the oldest. Out of time, the best so far (none counted: the one covering the most).
    private async Task<Candidate> ChooseAsync(
        EventAggregation aggregation, List<Candidate> candidates, DateTimeOffset now, Action<string> choosing, Budget budget, CancellationToken cancellationToken)
    {
        var ordered = candidates.OrderByDescending(c => c.To - (c.From ?? DateTimeOffset.MinValue))
            .ThenByDescending(c => c.Interval).ThenBy(c => c.Entry.Definition.Id).ToList();
        var (from, to) = (candidates.Min(c => c.From), candidates.Max(c => c.To));
        var recent = now - Recent;
        if (from >= recent)
        {
            return ordered[0];
        }

        ordered = [.. ordered.Take(MaxCompared)];
        var count = aggregation with { Query = CountQuery with { Where = aggregation.Query.EventCondition } };
        var whole = ordered.ToLookup(c => (c.From - from ?? TimeSpan.Zero) + (to - c.To) <= MaxBehind);
        var best = ordered[0];
        var (counting, missed, byCount) = (best, false, false);

        // What each counted from the start of it all, and up to when.
        var known = new Dictionary<Candidate, (DateTimeOffset End, double Count)>();
        try
        {
            await CompareAsync();
        }
        catch (Exception) when (budget.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            missed = true;
            LogTooSlow(counting.Entry.Definition.Name);
        }

        if (missed)
        {
            LogChosen(best.Entry.Definition.Name, byCount ? "which counted the most events of those that could be" : "which covers the most of the range");
        }

        return best;

        async Task CompareAsync()
        {
            var compared = whole[true].ToList();
            if (compared.Count > 1)
            {
                var end = End(to, compared);
                double? most = null;

                // The likely quickest first (fewest keys, then the longest interval), each with an equal part of the time
                // left, so one that takes too long is left out and another answers.
                var waiting = compared.Count;
                foreach (var candidate in compared.OrderBy(c => c.Match.Shape.Keys.Count).ThenByDescending(c => c.Interval))
                {
                    using var part = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    if (budget.Left is { } left && waiting > 1)
                    {
                        part.CancelAfter(left / waiting);
                    }

                    waiting--;
                    if (await CountAsync(candidate, from, end, part.Token) is { } counted
                        && (most is null || counted > most || (counted == most && ordered.IndexOf(candidate) < ordered.IndexOf(best))))
                    {
                        (best, most, byCount) = (candidate, counted, true);
                    }
                }
            }

            // One that leaves more to the events (kept for less, still building, failing for days) is counted only over what
            // it has, reading next to none of them; counting the best there reads events only where answering from it would.
            // Only if it has more there (events deleted since) are both counted over it all.
            foreach (var candidate in whole[false].Where(c => c != best))
            {
                var there = End(candidate.To, [candidate, best]);
                if (await CountAsync(candidate, candidate.From, there) is not { } own)
                {
                    continue;
                }

                var others = await CountAsync(best, candidate.From, there);
                if (others is { } o && own <= o * Fuller)
                {
                    continue;
                }

                // Up to where the best was counted already, if that is later: the events from the earlier end on are all there
                // for any (see End), and it needn't be counted again.
                var end = End(to, [candidate, best]);
                if (known.TryGetValue(best, out var sofar) && sofar.End > end)
                {
                    end = sofar.End;
                }

                if (await CountAsync(candidate, from, end) is not { } all)
                {
                    continue;
                }

                // As many were counted for the best already, over it all or a part of that it would count the same in it: no
                // need to count again (which might fail now, or take the time left).
                var has = known.TryGetValue(best, out var counted);
                if (has && all <= counted.Count && Holds(best, counted.End, end))
                {
                    continue;
                }

                // Until the best so far is counted over it all too, or if the time runs out first: the one that has counted
                // more, though the best's count may end earlier. One never counted from the start has none to set against it.
                var before = best;
                (best, byCount) = (has && all <= counted.Count ? before : candidate, true);
                if (has && counted.End == end)
                {
                    continue;
                }

                // One whose read fails here isn't kept for what it counted of a part.
                best = await CountAsync(before, from, end) is { } most && all <= most ? before : candidate;
            }
        }

        // Whether what a rollup counted up to counted is also in what it counts up to end: not where the first ends inside one
        // of its buckets, whose events it then reads and may hold fewer of (or more) than the bucket.
        static bool Holds(Candidate candidate, DateTimeOffset counted, DateTimeOffset end) =>
            counted == end || (counted < end && (counted >= candidate.To || AlignDown(counted, candidate.Interval) == counted));

        // Where rollups all reach into the last day, counting stops where each does: from there on, the events are all
        // there for any. Not if that leaves part of a longer interval's bucket from before then to the events.
        DateTimeOffset End(DateTimeOffset until, List<Candidate> all)
        {
            var reached = all.Min(c => c.To);
            return reached < until && all.All(c => c.To <= reached ? c.To >= recent : AlignDown(reached, c.Interval) >= recent) ? reached : until;
        }

        // The events a rollup answers with from start to end; null when it can't be read (it then isn't chosen for them).
        async Task<double?> CountAsync(Candidate candidate, DateTimeOffset? start, DateTimeOffset end, CancellationToken? within = null)
        {
            var token = within ?? budget.Token;
            counting = candidate;
            choosing(candidate.Entry.Definition.Name);
            var over = count with { From = start, To = end };
            if (RollupMatcher.Match(over.Query, candidate.Match.Shape) is not { } match)
            {
                return null;
            }

            var rowsFrom = start is { } s ? AlignUp(candidate.From > s ? candidate.From.Value : s, candidate.Interval) : (DateTimeOffset?)null;
            var rowsTo = AlignDown(end < candidate.To ? end : candidate.To, candidate.Interval);
            try
            {
                var counted = rowsFrom >= rowsTo
                    ? await events.AggregateAsync(over, token)
                    : await store.AggregateRollupAsync(Read(over, new Candidate(candidate.Entry, match, rowsFrom, rowsTo)), token);
                var value = Convert.ToDouble(counted.Rows[0][0], CultureInfo.InvariantCulture);
                if (start == from && !(known.TryGetValue(candidate, out var before) && before.End > end))
                {
                    known[candidate] = (end, value);
                }

                return value;
            }
            catch (QueryTooLargeException)
            {
                // As it would be each time: not worth a warning.
                missed = true;
                return null;
            }
            catch (Exception) when (token.IsCancellationRequested && !budget.Token.IsCancellationRequested)
            {
                missed = true;
                LogTooSlow(candidate.Entry.Definition.Name);
                return null;
            }
            catch (Exception ex) when (!budget.Token.IsCancellationRequested)
            {
                missed = true;
                LogNotCounted(ex, candidate.Entry.Definition.Name);
                return null;
            }
        }
    }

    private static RollupAggregation Read(EventAggregation aggregation, Candidate rollup) => new()
    {
        Key = rollup.Entry.Definition.DataKey,
        Match = rollup.Match,
        Events = aggregation,
        RowsFrom = rollup.From,
        RowsTo = rollup.To,
    };

    /// <summary>
    /// The buckets of a rollup a query from <paramref name="from"/> to <paramref name="to"/> reads (from null: from the
    /// start): whole buckets of <paramref name="interval"/> inside the range, before <paramref name="watermark"/> and not
    /// before <paramref name="cutoff"/> (its retention); null when there are none. Over all time (no
    /// <paramref name="from"/>), only a rollup that has kept every bucket (no cutoff) is read.
    /// </summary>
    public static (DateTimeOffset? From, DateTimeOffset To)? Coverage(
        DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset watermark, TimeSpan interval, DateTimeOffset? cutoff)
    {
        if (to is { } end && end.UtcTicks < 2 * interval.Ticks)
        {
            // Ends before a bucket boundary there is (year 1): nothing built there.
            return null;
        }

        DateTimeOffset? rowsFrom = null;
        if (from is { } f)
        {
            if (f.UtcTicks < 2 * interval.Ticks || f >= watermark)
            {
                // No bucket boundary before it (year 1), or nothing built from it (nor a bucket bound after the last
                // there is): the events answer.
                return null;
            }

            rowsFrom = AlignUp(f, interval);
            if (cutoff is { } c && c > rowsFrom)
            {
                rowsFrom = c;
            }
        }
        else if (cutoff is not null)
        {
            return null;
        }

        var rowsTo = to is { } t && AlignDown(t, interval) < watermark ? AlignDown(t, interval) : watermark;
        return rowsFrom is { } start && start >= rowsTo ? null : (rowsFrom, rowsTo);
    }

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>
    /// The first bucket of a rollup a query as of <paramref name="now"/> reads (null: all of them): the first one kept as
    /// of then, so a range as long as the rollup is kept is read whole also a little later (a scheduled report's run), but
    /// none that is about to be deleted by the <paramref name="clock"/>, half of the margin <see cref="RollupRunner"/>
    /// leaves before it deletes one.
    /// </summary>
    public static DateTimeOffset? Cutoff(RollupDefinition rollup, DateTimeOffset now, DateTimeOffset clock) =>
        rollup.RetainDays is { } days
            ? Later(AlignUp(now - TimeSpan.FromDays(days), rollup.Interval), AlignDown(clock - TimeSpan.FromDays(days) - (RollupRunner.RetentionMargin / 2), rollup.Interval))
            : null;

    /// <summary>The start of the bucket of <paramref name="interval"/> holding <paramref name="time"/> (buckets from the Unix epoch).</summary>
    public static DateTimeOffset AlignDown(DateTimeOffset time, TimeSpan interval)
    {
        var ticks = (time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) % interval.Ticks;
        return new DateTimeOffset(time.UtcTicks - (ticks < 0 ? ticks + interval.Ticks : ticks), TimeSpan.Zero);
    }

    /// <summary>The first bucket start of <paramref name="interval"/> at or after <paramref name="time"/>.</summary>
    public static DateTimeOffset AlignUp(DateTimeOffset time, TimeSpan interval)
    {
        var down = AlignDown(time, interval);
        return down == time ? down : down + interval;
    }

    // The time choosing a rollup may take; none set: as long as the query.
    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _source;
        private readonly TimeSpan _allowed;
        private readonly long _started = Stopwatch.GetTimestamp();

        public Budget(TimeSpan allowed, CancellationToken cancellationToken)
        {
            _allowed = allowed;
            _source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (allowed > TimeSpan.Zero)
            {
                _source.CancelAfter(allowed);
            }
        }

        public CancellationToken Token => _source.Token;

        public TimeSpan? Left => _allowed <= TimeSpan.Zero ? null
            : _allowed - Stopwatch.GetElapsedTime(_started) is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

        public void Dispose() => _source.Dispose();
    }

    // A rollup that matches a query, and the buckets of its range it would read: from From (null: the start) to To.
    private sealed record Candidate(RollupEntry Entry, RollupMatch Match, DateTimeOffset? From, DateTimeOffset To)
    {
        public TimeSpan Interval => Match.Shape.Interval;
    }

    [LoggerMessage(LogLevel.Warning, "Reading which rollups there are took too long; the query reads the events instead")]
    private partial void LogNoneRead();

    [LoggerMessage(LogLevel.Warning, "Counting the events of rollup {Rollup}, to choose one for a query, failed")]
    private partial void LogNotCounted(Exception exception, string rollup);

    [LoggerMessage(LogLevel.Warning, "Counting the events of rollup {Rollup}, to choose one for a query, took too long")]
    private partial void LogTooSlow(string rollup);

    [LoggerMessage(LogLevel.Information, "The query reads rollup {Chosen}, {Why}; another may hold more")]
    private partial void LogChosen(string chosen, string why);

    [LoggerMessage(LogLevel.Warning, "Reading rollup {Rollup} failed; the query reads the events instead")]
    private partial void LogFailed(Exception exception, string rollup);
}
