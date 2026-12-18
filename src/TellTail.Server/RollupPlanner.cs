using System.Globalization;
using Microsoft.EntityFrameworkCore;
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
/// Answers a <c>select</c> query from a rollup when one matches it (<see cref="RollupMatcher"/>) and has built some of
/// its range: the buckets the rollup has (whole buckets inside the range, before its watermark, not expired), plus the
/// events in the rest of the range, aggregated the same way. While retention has deleted none of the events, that is the
/// result the events give (sums and averages up to floating-point rounding; late events once they are built in). Of
/// several rollups that match, the one that counted the most events over the range answers: each holds some of the events
/// there ever were (retention may have deleted some before one was started, or late ones been left out of another), so
/// that one misses the fewest. Buckets before a rollup's floor (expired) are never read.
/// </summary>
/// <remarks>
/// Only <c>POST /api/query</c> (the Events chart, dashboard panels, the CLI) asks, and only for a query with a range
/// start, or over all time from a rollup that keeps its buckets for good. Piped and metric queries, alert rules and the
/// event list always read the events. A rollup keeps buckets of events the store has since deleted (its own retention is
/// separate): over such times the result counts what was stored then.
/// </remarks>
public sealed partial class RollupPlanner(RollupCatalog catalog, IRollupStore store, TimeProvider time, ILogger<RollupPlanner> logger)
{
    // The most rollups whose events are counted to choose one (those covering the most of the range).
    private const int MaxCompared = 5;

    // What a rollup may leave to the events, of what another covers, and still be compared: a partial day at each end (a
    // day is the longest interval).
    private static readonly TimeSpan MaxBehind = TimeSpan.FromDays(2);

    // Retention is in whole days, so events of the last day are all there still.
    private static readonly TimeSpan Recent = TimeSpan.FromDays(1);

    private static readonly AggregateQuery CountQuery = TqlParser.ParseAggregate("select count(*)");

    /// <summary>The query's result from a rollup, or null when none can answer it (read the events instead).</summary>
    public async Task<AggregateResult?> TryAggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregation);
        if (aggregation.Ranges is not null || aggregation.Query.Pipeline is not null)
        {
            return null;
        }

        string? name = null;
        try
        {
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
        var definitions = await catalog.DefinitionsAsync(cancellationToken);
        if (definitions.Count == 0)
        {
            return null;
        }

        var progress = await catalog.ProgressAsync(cancellationToken);
        var now = aggregation.Now ?? time.GetUtcNow();
        var candidates = new List<Candidate>();
        foreach (var entry in definitions)
        {
            if (entry.Shape is { } shape
                && progress.TryGetValue(entry.Definition.DataKey, out var built) && built.Signature == shape.Signature
                && RollupMatcher.Match(aggregation.Query, shape) is { } match
                && Coverage(aggregation.From, aggregation.To, built.Watermark, shape.Interval, Later(Cutoff(entry.Definition, now), built.Floor)) is { } covered)
            {
                candidates.Add(new Candidate(entry, match, covered.From, covered.To));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var chosen = candidates.Count == 1 ? candidates[0] : await ChooseAsync(aggregation, candidates, now, choosing, cancellationToken);
        choosing(chosen.Entry.Definition.Name);
        var result = await store.AggregateRollupAsync(Read(aggregation, chosen, chosen.To), cancellationToken);
        return result with { Rollup = new RollupUse(chosen.Entry.Definition.Id, chosen.Entry.Definition.Name, chosen.From, chosen.To) };
    }

    // The rollup that counted the most events of the query's filter, over what any of them covers (the events are the same
    // for all outside it); of those that counted as many, the one covering the most of the range, then the longest interval
    // (fewer rows), then the oldest. One that leaves more than MaxBehind of it to the events is passed over: counting those
    // would cost what a rollup saves (one just made, still building; one that failed for days).
    private async Task<Candidate> ChooseAsync(
        EventAggregation aggregation, List<Candidate> candidates, DateTimeOffset now, Action<string> choosing, CancellationToken cancellationToken)
    {
        var ordered = candidates.OrderByDescending(c => c.To - (c.From ?? DateTimeOffset.MinValue))
            .ThenByDescending(c => c.Interval).ThenBy(c => c.Entry.Definition.Id).ToList();
        var (from, to) = (candidates.Min(c => c.From), candidates.Max(c => c.To));
        if (from >= now - Recent)
        {
            return ordered[0];
        }

        var compared = ordered.Where(c => (c.From - from ?? TimeSpan.Zero) + (to - c.To) <= MaxBehind).Take(MaxCompared).ToList();
        if (compared.Count < 2)
        {
            return ordered[0];
        }

        // Where all reach into the last day, only to where each does: from there on, the events are all there for any.
        var end = compared.Min(c => c.To);
        if (end < now - Recent || compared.Any(c => c.From >= AlignDown(end, c.Interval)))
        {
            end = to;
        }

        var count = aggregation with { Query = CountQuery with { Where = aggregation.Query.Where }, From = from, To = end };
        (Candidate Candidate, double Events)? best = null;
        foreach (var candidate in compared)
        {
            choosing(candidate.Entry.Definition.Name);
            if (RollupMatcher.Match(count.Query, candidate.Match.Shape) is not { } match)
            {
                continue;
            }

            var reach = AlignDown(end, candidate.Interval);
            var counted = await store.AggregateRollupAsync(Read(count, candidate with { Match = match }, reach < candidate.To ? reach : candidate.To), cancellationToken);
            var events = Convert.ToDouble(counted.Rows[0][0], CultureInfo.InvariantCulture);
            if (best is not { } b || events > b.Events)
            {
                best = (candidate, events);
            }
        }

        return best?.Candidate ?? ordered[0];
    }

    private static RollupAggregation Read(EventAggregation aggregation, Candidate rollup, DateTimeOffset to) => new()
    {
        Key = rollup.Entry.Definition.DataKey,
        Match = rollup.Match,
        Events = aggregation,
        RowsFrom = rollup.From,
        RowsTo = to,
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

    /// <summary>The first bucket a rollup still keeps as of <paramref name="now"/> (null: all of them).</summary>
    public static DateTimeOffset? Cutoff(RollupDefinition rollup, DateTimeOffset now) =>
        rollup.RetainDays is { } days ? AlignUp(now - TimeSpan.FromDays(days), rollup.Interval) : null;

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

    // A rollup that matches a query, and the buckets of its range it would read: from From (null: the start) to To.
    private sealed record Candidate(RollupEntry Entry, RollupMatch Match, DateTimeOffset? From, DateTimeOffset To)
    {
        public TimeSpan Interval => Match.Shape.Interval;
    }

    [LoggerMessage(LogLevel.Warning, "Reading rollup {Rollup} failed; the query reads the events instead")]
    private partial void LogFailed(Exception exception, string rollup);
}
