using TellTail.Query;

namespace TellTail.Core.Profiles;

/// <summary>Write side of a profile storage backend.</summary>
public interface IProfileStore
{
    /// <summary>Durably appends a batch of profile samples; returns once they are committed.</summary>
    Task AppendAsync(IReadOnlyList<ProfileSample> samples, CancellationToken cancellationToken = default);
}

/// <summary>Read side of a profile storage backend. Queries stop when cancelled.</summary>
public interface IProfileQuery
{
    /// <summary>
    /// The services and profile types (sample type and unit) with a profile starting in the range, by service, type then
    /// unit; at most <see cref="ProfileTypeQuery.Limit"/>.
    /// </summary>
    Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// The filter's samples summed by stack, largest first: at most <paramref name="maxStacks"/> stacks, with the total
    /// of every matching sample and how many distinct stacks matched. Reading stops before the first stack that would
    /// take the stacks' <see cref="ProfileSample.StackSize"/> past <paramref name="maxSize"/>, chosen from the stored
    /// sizes before any frames are read, so a flame graph of many deep stacks or long names stays bounded in the
    /// database and here alike. Frame names are shared (one string per distinct name).
    /// </summary>
    Task<ProfileStacks> ReadStacksAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// The filter's samples summed per time bucket of <paramref name="step"/> (aligned to whole multiples in UTC) by the
    /// profile's start, oldest first; buckets without samples are left out. Only profiles starting in the filter's range count.
    /// </summary>
    Task<IReadOnlyList<ProfilePoint>> ReadSeriesAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default);
}

/// <summary>One service's profile type: its samples' total and when a profile of it last started.</summary>
/// <param name="Service">Null for profiles sent without one.</param>
/// <param name="Type">The sample type, e.g. <c>cpu</c>.</param>
/// <param name="Unit">e.g. <c>nanoseconds</c>.</param>
/// <param name="Profiles">Distinct profiles in the range (on ClickHouse exact up to 4,000, then an estimate within about 1%).</param>
public sealed record ProfileTypeInfo(string? Service, string Type, string Unit, long Profiles, long Total, DateTimeOffset LastSeen);

/// <summary>Parameters for <see cref="IProfileQuery.ListProfileTypesAsync"/>.</summary>
public sealed record ProfileTypeQuery
{
    public const int DefaultLimit = 1000;
    public const int MaxLimit = 10_000;

    /// <summary>Most rows to return, clamped to [1, <see cref="MaxLimit"/> + 1] (one past the API's cap, to tell whether more matched).</summary>
    public int Limit
    {
        get;
        init => field = Math.Clamp(value, 1, MaxLimit + 1);
    } = DefaultLimit;

    /// <summary>Only profiles starting at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only profiles starting before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Only samples this matches (as <see cref="ProfileFilter.Scope"/>); every sample when null.</summary>
    public Predicate? Scope { get; init; }
}

/// <summary>Which samples a flame graph or series reads.</summary>
public sealed record ProfileFilter
{
    /// <summary>
    /// How long before <see cref="From"/> a flame graph looks for profiles still running at <see cref="From"/>: a
    /// profile is read when it overlaps the range, but stores only prune by its start, so one started earlier than this
    /// isn't. Continuous profilers send a profile every 10 to 60 seconds.
    /// </summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromMinutes(5);

    /// <summary>The sample type, e.g. <c>cpu</c>.</summary>
    public required string Type { get; init; }

    public required string Unit { get; init; }

    /// <summary>Only this service's profiles; every service's when null.</summary>
    public string? Service { get; init; }

    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? To { get; init; }

    /// <summary>Only samples taken in this trace (lower-case hex).</summary>
    public string? TraceId { get; init; }

    /// <summary>Only samples taken in this span (lower-case hex).</summary>
    public string? SpanId { get; init; }

    /// <summary>
    /// Only samples this matches (a caller's access scope, <c>AccessScope.ResourceFilter</c>): a filter reading only
    /// <c>@Service</c>, <c>@Environment</c>, <c>@Resource.&lt;key&gt;</c> and <c>@Timestamp</c>; every sample when null.
    /// </summary>
    public Predicate? Scope { get; init; }

    /// <summary>
    /// Where a flame graph starts reading: <see cref="Lookback"/> before <see cref="From"/>, so profiles that started
    /// before the range and end in it are read (each then kept when it ends after <see cref="From"/>).
    /// </summary>
    public DateTimeOffset? ReadFrom => From is { } from && from - DateTimeOffset.MinValue > Lookback ? from - Lookback : From;
}

/// <summary>A filter's samples summed by stack.</summary>
/// <param name="Stacks">The largest stacks, largest first (frames root first).</param>
/// <param name="Total">The sum of every matching sample, including stacks not returned.</param>
/// <param name="StackCount">Distinct stacks that matched.</param>
public sealed record ProfileStacks(IReadOnlyList<StackValue> Stacks, long Total, long StackCount);

/// <summary>One stack (frames root first) and its summed value.</summary>
public sealed record StackValue(IReadOnlyList<string> Stack, long Value);

/// <summary>A series bucket: its start and the summed value of profiles starting in it.</summary>
public sealed record ProfilePoint(DateTimeOffset Time, long Value);

/// <summary>
/// Shares the frame names a store reads for one flame graph: one string per distinct name however many stacks hold it,
/// so what a read keeps grows with its distinct names, not with every frame of every stack.
/// </summary>
public sealed class FrameNames
{
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

    /// <summary>Distinct names seen.</summary>
    public int Count => _names.Count;

    /// <summary><paramref name="frames"/> with each name replaced by the first equal one seen.</summary>
    public string[] Share(IEnumerable<string> frames) => [.. frames.Select(Share)];

    public string Share(string name)
    {
        if (_names.TryGetValue(name, out var shared))
        {
            return shared;
        }

        _names[name] = name;
        return name;
    }
}
