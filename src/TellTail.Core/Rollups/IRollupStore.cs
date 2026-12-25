using TellTail.Core.Events;
using TellTail.Query.Rollups;

namespace TellTail.Core.Rollups;

/// <summary>
/// The event store's side of rollups: each rollup's rows (partial aggregates per bucket and group, see
/// <see cref="RollupShape"/>) and how far they reach, kept with the events so the two stay consistent (a store that is
/// restored or migrated has the rows of its events or none). A rollup's rows are keyed by its data key, which changes
/// whenever what it stores does (its query or interval), so rows are never read under another definition.
/// </summary>
/// <remarks>
/// A rollup covers every bucket before its watermark and not before its floor (where its expired buckets end): rows are
/// written a bucket range at a time, for every event the store holds there, and the watermark only moves forward past
/// ranges written (or holding no events). Writing a range again replaces all its rows (groups the events no longer have
/// included), so a range written twice (a leader that failed over part-way) holds it once.
/// </remarks>
public interface IRollupStore
{
    /// <summary>Every rollup the store holds rows of (by data key), with how far they reach and in which layout.</summary>
    Task<IReadOnlyDictionary<Guid, RollupProgress>> ListRollupsAsync(CancellationToken cancellationToken = default);

    /// <summary>The time of the oldest stored event at or after <paramref name="after"/> (any, when null); null when there is none.</summary>
    Task<DateTimeOffset?> FirstEventAsync(DateTimeOffset? after, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a rollup: no rows, covered up to <paramref name="watermark"/> (where it starts reading events), rows in
    /// <paramref name="signature"/>'s layout, and with <paramref name="floor"/> (if any) from the start, all at once.
    /// Replaces whatever the key held.
    /// </summary>
    Task StartRollupAsync(
        Guid key, string signature, DateTimeOffset watermark, DateTimeOffset? floor = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Aggregates the events from <see cref="RollupWrite.From"/> to <see cref="RollupWrite.To"/> (bucket bounds) into
    /// the rollup's rows, replacing its rows there; with <see cref="RollupWrite.Advance"/>, also moves its watermark from
    /// <c>From</c> to <c>To</c>.
    /// </summary>
    Task WriteRollupAsync(RollupWrite write, CancellationToken cancellationToken = default);

    /// <summary>Moves a rollup's watermark from <paramref name="from"/> to <paramref name="to"/> without writing rows: no event lies between.</summary>
    Task AdvanceRollupAsync(Guid key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    /// <summary>Deletes a rollup's rows and watermark.</summary>
    Task DeleteRollupAsync(Guid key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears a rollup's <see cref="RollupProgress.Restored"/> mark: a definition here builds it now, so from then on it
    /// is kept and deleted as any other (nothing to do when it isn't marked, or isn't there).
    /// </summary>
    Task AdoptRollupAsync(Guid key, CancellationToken cancellationToken = default);

    /// <summary>
    /// How far the retention of the server an event data snapshot was taken on may have deleted the events restored from
    /// it, until this server's own record of retention holds it (<see cref="ClearRestoredRetentionAsync"/>); empty when
    /// none is waiting. Rollups restored with those events count what it deleted: late events are never built in before it.
    /// </summary>
    Task<IReadOnlyList<RetentionReach>> ListRestoredRetentionAsync(CancellationToken cancellationToken = default);

    /// <summary>Forgets what <see cref="ListRestoredRetentionAsync"/> lists, once this server's own record of retention holds it.</summary>
    Task ClearRestoredRetentionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a rollup's rows of buckets before <paramref name="before"/> (its retention), its floor moving there first
    /// (never back), so no read takes the deleted buckets as covered.
    /// </summary>
    Task ExpireRollupAsync(Guid key, DateTimeOffset before, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a query over a rollup's rows from <see cref="RollupAggregation.RowsFrom"/> to
    /// <see cref="RollupAggregation.RowsTo"/>, and over the events in the rest of the query's range (before and after
    /// them), aggregated as the rollup does: the result the query gives over the events
    /// (<see cref="IEventQuery.AggregateAsync"/>).
    /// </summary>
    Task<AggregateResult> AggregateRollupAsync(RollupAggregation aggregation, CancellationToken cancellationToken = default);

    /// <summary>
    /// How much each rollup the store holds rows of (by data key) stores: its rows and about how many bytes they take
    /// (<see cref="RollupSize"/>).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, RollupSize>> RollupSizesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// How far a rollup's rows reach: every bucket before <paramref name="Watermark"/> and not before <paramref name="Floor"/>
/// (null: from the start; buckets before it expired), in <paramref name="Signature"/>'s layout
/// (<see cref="RollupShape.Signature"/>).
/// </summary>
/// <param name="Restored">
/// When the rows were restored from an event data snapshot, until a definition here builds them
/// (<see cref="IRollupStore.AdoptRollupAsync"/>): a metadata backup restored later may still claim them by data key, so
/// they are kept a while though no definition has them yet. Null for rows built here.
/// </param>
public sealed record RollupProgress(DateTimeOffset Watermark, string Signature, DateTimeOffset? Floor = null, DateTimeOffset? Restored = null)
{
    /// <summary>
    /// Whether its rows hold every bucket from <paramref name="from"/> (null: the start) to <paramref name="to"/>, in
    /// <paramref name="signature"/>'s layout.
    /// </summary>
    public bool Covers(string signature, DateTimeOffset? from, DateTimeOffset to) =>
        Signature == signature && to <= Watermark && (Floor is not { } floor || from is { } start && start >= floor);
}

/// <summary>Rows to write: <paramref name="Shape"/>'s partial aggregates of the events from <paramref name="From"/> to <paramref name="To"/>.</summary>
/// <param name="Advance">Also move the watermark from <paramref name="From"/> to <paramref name="To"/> (it must be at <paramref name="From"/>).</param>
public sealed record RollupWrite(Guid Key, RollupShape Shape, DateTimeOffset From, DateTimeOffset To, bool Advance);

/// <summary>A rollup's stored rows (expired ones the store hasn't deleted yet included) and about how many bytes they take on disk.</summary>
public sealed record RollupSize(long Rows, long Bytes)
{
    /// <summary>The bytes from which a rollup counts as large (1 GiB): the Rollups page warns.</summary>
    public const long LargeBytes = 1L << 30;

    /// <summary>The rows from which a rollup counts as large (100,000,000).</summary>
    public const long LargeRows = 100_000_000;

    /// <summary>Whether it is large enough that its definition is worth a second look (<see cref="LargeBytes"/>, <see cref="LargeRows"/>).</summary>
    public bool Large => Bytes >= LargeBytes || Rows >= LargeRows;
}

/// <summary>A query answered from a rollup's rows (see <see cref="IRollupStore.AggregateRollupAsync"/>).</summary>
public sealed record RollupAggregation
{
    /// <summary>The rollup's data key.</summary>
    public required Guid Key { get; init; }

    /// <summary>How the query reads the rollup's rows.</summary>
    public required RollupMatch Match { get; init; }

    /// <summary>The query, as the events would answer it (its range, <c>now()</c> and row limit).</summary>
    public required EventAggregation Events { get; init; }

    /// <summary>The first bucket read from the rollup's rows (a bucket bound); null from the start.</summary>
    public DateTimeOffset? RowsFrom { get; init; }

    /// <summary>Where the rollup's rows read stop (a bucket bound, at most its watermark); events are read from here.</summary>
    public required DateTimeOffset RowsTo { get; init; }

    /// <summary>
    /// The time ranges read from the events: before <see cref="RowsFrom"/> (from the query's start), and from
    /// <see cref="RowsTo"/> (to the query's end, or open).
    /// </summary>
    public (TimeWindow? Before, (DateTimeOffset From, DateTimeOffset? To)? After) EventRanges
    {
        get
        {
            TimeWindow? before = Events.From is { } from && RowsFrom is { } rowsFrom && from < rowsFrom ? new TimeWindow(from, rowsFrom) : null;
            (DateTimeOffset, DateTimeOffset?)? after = Events.To is { } to && to <= RowsTo ? null : (RowsTo, Events.To);
            return (before, after);
        }
    }
}

/// <summary>
/// A query result read partly from a rollup (<see cref="AggregateResult.Rollup"/>): its rows from <paramref name="From"/>
/// (null: from the start) to <paramref name="To"/>, events for the rest of the range.
/// </summary>
public sealed record RollupUse(int Id, string Name, DateTimeOffset? From, DateTimeOffset To);

/// <summary>
/// How far a server's retention may have deleted events matching <paramref name="Filter"/> (TQL; null: any event): those
/// stamped before <paramref name="Before"/>, by policies no retention pass there applied after <paramref name="Settled"/>.
/// Carried by event data snapshots from the server they were taken on into the one they're restored into
/// (<see cref="IRollupStore.ListRestoredRetentionAsync"/>).
/// </summary>
public sealed record RetentionReach(string? Filter, DateTimeOffset Before, DateTimeOffset Settled);
