namespace TellTail.Data.Rollups;

/// <summary>
/// A rollup: a <c>select</c> query's counts, sums, minimums and maximums per bucket of <see cref="Interval"/> and group,
/// kept by the event store (see <c>TellTail.Core.Rollups.IRollupStore</c>) so that queries over long ranges add them up
/// instead of reading every event (see <c>TellTail.Query.Rollups.RollupShape</c> for what a query may be, and
/// <c>RollupMatcher</c> for which queries read it).
/// </summary>
public sealed class RollupDefinition
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;

    /// <summary>The most rollups there are: each is kept up as events arrive, and checked for each query.</summary>
    public const int MaxCount = 50;

    /// <summary>
    /// The advisory lock (Postgres) a new rollup holds from counting them to its commit, so concurrent ones can't pass
    /// <see cref="MaxCount"/> together.
    /// </summary>
    public const long LockKey = 0x5454_4C45_4144_0008;

    /// <summary>The longest <see cref="RetainDays"/>: ten years.</summary>
    public const int MaxRetainDays = 3650;

    /// <summary>The longest <see cref="BuildError"/> kept (longer ones are cut).</summary>
    public const int MaxBuildErrorLength = 1000;

    /// <summary><see cref="ManagedBy"/> for a rollup the startup template directory declares.</summary>
    public const string ManagedByTemplates = "templates";

    /// <summary>The longest <see cref="ManagedBy"/>.</summary>
    public const int MaxManagedByLength = 50;

    public int Id { get; set; }

    public required string Name { get; set; }

    /// <summary><see cref="Name"/> upper-cased (invariant); unique, so names differ by more than case.</summary>
    public required string NormalizedName { get; set; }

    public string? Description { get; set; }

    /// <summary>The <c>select</c> query (TQL) whose aggregates are kept, without <c>time()</c>.</summary>
    public required string Query { get; set; }

    /// <summary>The bucket width: a whole number of minutes, from 1m to 1d.</summary>
    public TimeSpan Interval { get; set; }

    /// <summary>How many days of buckets are kept; null keeps them for good. Independent of how long events are kept.</summary>
    public int? RetainDays { get; set; }

    /// <summary>
    /// What the event store keeps the rollup's buckets under. A new one whenever what it keeps changes (its query or
    /// interval) or it is rebuilt: the buckets are then built again from the events, and the old ones deleted.
    /// </summary>
    public Guid DataKey { get; set; }

    /// <summary>
    /// When <see cref="DataKey"/> was given: its buckets were all built after this, so retention boundaries settled well
    /// before (<c>RetentionSettings.DeletedBefore</c>) don't hold it back.
    /// </summary>
    public DateTimeOffset DataKeyAt { get; set; }

    /// <summary>
    /// Why the leader's last pass couldn't build the buckets of <see cref="DataKey"/> (it tries again each pass); null
    /// once one could, and when <see cref="DataKey"/> changes.
    /// </summary>
    public string? BuildError { get; set; }

    /// <summary>
    /// What declares the rollup, if anything does: <see cref="ManagedByTemplates"/> once a startup apply of the template
    /// directory (not create-only) creates, updates or finds it as declared. Edits through the API still work and are
    /// overwritten at the next start; a startup apply deletes the managed rollups the directory no longer declares. Never
    /// cleared: it stays until the rollup is deleted, also when startup applies are turned off.
    /// </summary>
    public string? ManagedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The key <see cref="NormalizedName"/> holds for <paramref name="name"/>.</summary>
    public static string Normalize(string name) => name.ToUpperInvariant();
}

/// <summary>
/// An hour of event time in which some node committed events after rollups may have been built past it (late or
/// backfilled events): the leader builds the rollups' buckets in that hour again, then deletes the mark.
/// </summary>
public sealed class RollupLateHour
{
    public long Id { get; set; }

    /// <summary>The hour's start, as whole hours since the Unix epoch.</summary>
    public long Hour { get; set; }

    /// <summary>
    /// Where in the hour its earliest late event is, in ticks from the hour's start: the hour is built again from that
    /// event's bucket (none, when the rollup hasn't built that far yet).
    /// </summary>
    public long FromTicks { get; set; }

    /// <summary>
    /// The one rollup (by its <see cref="RollupDefinition.DataKey"/>) to build the hour again in: one whose rewrite of it
    /// failed, tried again; null for every rollup.
    /// </summary>
    public Guid? DataKey { get; set; }

    /// <summary>
    /// Its place in the leader's queue, carried by a save that replaces earlier notes of the hour (the earliest of their
    /// places), so an hour noted again keeps its turn; null: its own <see cref="Id"/>.
    /// </summary>
    public long? Queued { get; set; }
}
