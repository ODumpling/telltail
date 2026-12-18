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
/// events in the rest of the range, aggregated the same way, so the result is the one the events give (sums and averages
/// up to floating-point rounding; with events deleted since counted too, and late ones left out where they may have been). Of several that match: where the range starts before one of them was started, the one
/// started first (it counted every event the other did, and may hold some deleted before the other was started), unless
/// late events were left out of its buckets there, or the other's buckets go back further, or on over times more than a
/// day ago; then the one whose buckets go back furthest; then one no late events were left out of; then the one covering
/// the most of the range; then the longest interval; then the oldest. Buckets before a rollup's floor (expired) are never read.
/// </summary>
/// <remarks>
/// Only <c>POST /api/query</c> (the Events chart, dashboard panels, the CLI) asks, and only for a query with a range
/// start, or over all time from a rollup that keeps its buckets for good. Piped and metric queries, alert rules and the
/// event list always read the events. A rollup keeps buckets of events the store has since deleted (its own retention is
/// separate): over such times the result counts what was stored then.
/// </remarks>
public sealed partial class RollupPlanner(RollupCatalog catalog, IRollupStore store, TimeProvider time, ILogger<RollupPlanner> logger)
{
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
        (RollupEntry Entry, RollupMatch Match, Reach Reach)? best = null;
        foreach (var entry in definitions)
        {
            if (entry.Shape is not { } shape
                || !progress.TryGetValue(entry.Definition.DataKey, out var built) || built.Signature != shape.Signature
                || RollupMatcher.Match(aggregation.Query, shape) is not { } match
                || Coverage(aggregation.From, aggregation.To, built.Watermark, shape.Interval, Later(Cutoff(entry.Definition, now), built.Floor)) is not { } covered)
            {
                continue;
            }

            // The first bucket it still has: where it started, unless it has expired buckets since.
            var since = Later(built.Since, Later(Cutoff(entry.Definition, now), built.Floor))!.Value;
            var lacking = entry.Definition.LateSkippedTo is { } skipped && (covered.From is not { } first || first < skipped);
            var reach = new Reach(covered.From, covered.To, since, built.Started, shape.Interval, lacking);
            if (best is not { } b || Better(aggregation.From, now, reach, b.Reach))
            {
                best = (entry, match, reach);
            }
        }

        if (best is not { } chosen)
        {
            return null;
        }

        choosing(chosen.Entry.Definition.Name);
        var result = await store.AggregateRollupAsync(
            new RollupAggregation
            {
                Key = chosen.Entry.Definition.DataKey,
                Match = chosen.Match,
                Events = aggregation,
                RowsFrom = chosen.Reach.From,
                RowsTo = chosen.Reach.To,
            },
            cancellationToken);
        return result with { Rollup = new RollupUse(chosen.Entry.Definition.Id, chosen.Entry.Definition.Name, chosen.Reach.From, chosen.Reach.To) };
    }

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

    /// <summary>
    /// What a rollup would answer of a query's range: its buckets from <paramref name="From"/> (null: the start) to
    /// <paramref name="To"/>; its first bucket is <paramref name="Since"/> (where it started, or its first not expired);
    /// <paramref name="Lacking"/> when late events were left out of buckets it would read
    /// (<see cref="RollupDefinition.LateSkippedTo"/>).
    /// </summary>
    private readonly record struct Reach(
        DateTimeOffset? From, DateTimeOffset To, DateTimeOffset Since, DateTimeOffset Started, TimeSpan Interval, bool Lacking)
    {
        // The first bucket the query reads that it counted events for when it was started.
        public DateTimeOffset First => From is { } from && from > Since ? from : Since;
    }

    // Where the range starts before one was started, events may have been deleted before it was, which the one started
    // first holds, as it does all the other counted (whatever the other's first bucket: late events are built in before
    // it too), so it wins when it's read from no later than the other's first bucket. Not when late events were left out
    // of it there, which the other may count; nor when the other is read further, unless only over the last day, whose
    // events are sure to be there still (retention is in whole days).
    // Then, where the range starts before one's first bucket, the one whose first bucket read is earlier wins; then one
    // that lacks no late events (read as far, but for the last day); then the one covering more of the range (from the start beats any start); then the
    // longer interval (fewer rows).
    private static bool Better(DateTimeOffset? start, DateTimeOffset now, Reach a, Reach b)
    {
        if (a.Started != b.Started && (start is null || start < (a.Started > b.Started ? a.Started : b.Started)))
        {
            var (first, later) = a.Started < b.Started ? (a, b) : (b, a);
            if (!first.Lacking && (first.From is not { } from || from <= later.First) && Reaches(first, later))
            {
                return a.Started < b.Started;
            }
        }

        if ((start is null || start < (a.Since > b.Since ? a.Since : b.Since)) && a.First != b.First)
        {
            return a.First < b.First;
        }

        if (a.Lacking != b.Lacking && (a.Lacking ? Reaches(b, a) : Reaches(a, b)))
        {
            return b.Lacking;
        }

        if ((a.From is null) != (b.From is null))
        {
            return a.From is null;
        }

        var aSpan = a.To - (a.From ?? a.To);
        var bSpan = b.To - (b.From ?? b.To);
        if (a.From is null && a.To != b.To)
        {
            return a.To > b.To;
        }

        return aSpan != bSpan ? aSpan > bSpan : a.Interval > b.Interval;

        // Whether nothing is lost past where one's buckets end by reading it rather than the other.
        bool Reaches(Reach one, Reach other) => other.To <= one.To || one.To >= now - TimeSpan.FromDays(1);
    }

    [LoggerMessage(LogLevel.Warning, "Reading rollup {Rollup} failed; the query reads the events instead")]
    private partial void LogFailed(Exception exception, string rollup);
}
