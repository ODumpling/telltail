using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Errors;
using TellTail.Ingest.Errors;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Error groups: <c>/api/errors</c>. Events with an exception and spans with status Error are grouped at ingest by
/// fingerprint (<see cref="ErrorFingerprints"/>); a group's counts, trend and samples come from storage
/// (<see cref="IErrorGroupQuery"/>) over a time range, its title and status from the metadata (<see cref="ErrorGroup"/>).
/// Reads take a user or a read key; Editors resolve, ignore and reopen.
/// </summary>
public static class ErrorEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    /// <summary>Trend buckets per group in a list, and in a group's detail.</summary>
    public const int ListBuckets = 24;
    public const int DetailBuckets = 60;

    /// <summary>The range when neither end is given.</summary>
    public static readonly TimeSpan DefaultRange = TimeSpan.FromHours(24);

    private const int MaxServices = 20;

    public static RouteGroupBuilder MapErrorEndpoints(this RouteGroupBuilder api)
    {
        var errors = api.MapGroup("/errors");
        errors.MapGet("", List).WithName("ListErrorGroups").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        errors.MapGet("/{fingerprint}", Get).WithName("GetErrorGroup").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        errors.MapPut("/{fingerprint}/status", SetStatus).WithName("SetErrorGroupStatus").RequireAuthorization(UserAuthentication.EditorPolicy);
        return api;
    }

    /// <summary>
    /// The groups with occurrences in <c>from</c>..<c>to</c> (default: the last 24 hours), optionally of one
    /// <c>service</c> or <c>environment</c>, with <c>status</c> (<c>unresolved</c>, the default, which includes regressed;
    /// <c>resolved</c>; <c>ignored</c>; <c>all</c>) and text <c>q</c> (in the title, type, culprit or fingerprint), sorted by
    /// <c>sort</c> (<c>lastSeen</c>, the default; <c>firstSeen</c>; <c>count</c>), at most <c>limit</c> (1-200, default 50).
    /// Each has a trend of <see cref="ListBuckets"/> counts over the range. Groups are taken from the most recently seen
    /// <see cref="ErrorGroupSearch.DefaultLimit"/> in the range (<c>truncated</c> if there were more).
    /// </summary>
    private static async Task<IResult> List(
        DateTimeOffset? from, DateTimeOffset? to, string? status, string? q, string? sort, string? service, string? environment, int? limit,
        IErrorGroupQuery store, IEventQuery events, ITraceQuery traces, MetadataDbContext db, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (Range(from, to, now, limits.Value, time) is not ({ } start, { } end))
        {
            return RangeError(from, to, limits.Value, time);
        }

        var errors = new Dictionary<string, string[]>();
        if (!TryParseFilter(status, out var filter))
        {
            errors["status"] = ["Use unresolved, resolved, ignored or all."];
        }

        if (sort is not (null or "lastSeen" or "firstSeen" or "count"))
        {
            errors["sort"] = ["Use lastSeen, firstSeen or count."];
        }

        if (limit is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"The limit is 1 to {MaxLimit}."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors, title: "Invalid error group query");
        }

        var found = await store.ListErrorGroupsAsync(
            new ErrorGroupSearch { From = start, To = end, Service = Blank(service), Environment = Blank(environment) }, cancellationToken);
        var fingerprints = found.Groups.Select(g => g.Fingerprint).ToList();
        var rows = await LoadAsync(db, fingerprints, cancellationToken);

        var counts = new Dictionary<string, int> { ["unresolved"] = 0, ["resolved"] = 0, ["ignored"] = 0 };
        var matching = new List<(ErrorGroupStats Stats, ErrorGroup? Row)>();
        foreach (var stats in found.Groups)
        {
            var row = rows.GetValueOrDefault(stats.Fingerprint);
            if (q is { Length: > 0 } text && !Matches(row, stats.Fingerprint, text))
            {
                continue;
            }

            var effective = row?.StatusAt(now) ?? ErrorGroupStatus.Unresolved;
            counts[StatusName(effective)]++;
            if (filter is null || filter == effective)
            {
                matching.Add((stats, row));
            }
        }

        IEnumerable<(ErrorGroupStats Stats, ErrorGroup? Row)> ordered = sort switch
        {
            "count" => matching.OrderByDescending(g => g.Stats.Count).ThenByDescending(g => g.Stats.LastSeen),
            "firstSeen" => matching.OrderByDescending(g => FirstSeen(g.Stats, g.Row)).ThenByDescending(g => g.Stats.LastSeen),
            _ => matching,
        };
        var page = ordered.Take(limit ?? DefaultLimit).ToList();

        var trend = new ErrorGroupTrendQuery
        {
            Fingerprints = [.. page.Select(g => g.Stats.Fingerprint)],
            From = start,
            To = end,
            Bucket = Bucket(start, end, ListBuckets),
            Service = Blank(service),
            Environment = Blank(environment),
        };
        var trends = Trends(trend, await store.ErrorGroupTrendAsync(trend, cancellationToken));

        var groups = new List<ErrorGroupDto>(page.Count);
        foreach (var (stats, row) in page)
        {
            groups.Add(ToDto(row ?? await StandInAsync(stats, cancellationToken), stats, trends.GetValueOrDefault(stats.Fingerprint) ?? new long[trend.Buckets], now));
        }

        return TypedResults.Ok(new ErrorGroupPage(groups, start, end, (long)trend.Bucket.TotalSeconds, matching.Count, counts, found.Truncated));

        // Titles of groups the metadata doesn't have yet (just ingested): from a sample.
        async Task<ErrorGroup> StandInAsync(ErrorGroupStats stats, CancellationToken ct) =>
            StandIn(stats, await SampleSignatureAsync(events, traces, stats, ct));
    }

    /// <summary>
    /// One group over <c>from</c>..<c>to</c> (default: the last 24 hours): its counts, a trend of <see cref="DetailBuckets"/>,
    /// the most recent event (with its exception) and, for span errors, the most recent span. 404 when the group has
    /// neither a metadata row nor occurrences in the range.
    /// </summary>
    private static async Task<IResult> Get(
        string fingerprint, DateTimeOffset? from, DateTimeOffset? to, IErrorGroupQuery store, IEventQuery events, ITraceQuery traces,
        MetadataDbContext db, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!ErrorFingerprints.IsFingerprint(fingerprint))
        {
            return TypedResults.NotFound();
        }

        var now = time.GetUtcNow();
        if (Range(from, to, now, limits.Value, time) is not ({ } start, { } end))
        {
            return RangeError(from, to, limits.Value, time);
        }

        var row = await db.ErrorGroups.AsNoTracking().SingleOrDefaultAsync(g => g.Fingerprint == fingerprint, cancellationToken);
        var stats = (await store.ListErrorGroupsAsync(
            new ErrorGroupSearch { From = start, To = end, Fingerprints = [fingerprint], Limit = 1 }, cancellationToken)).Groups.SingleOrDefault();
        if (row is null && stats is null)
        {
            return TypedResults.NotFound();
        }

        stats ??= new ErrorGroupStats(fingerprint, 0, 0, row!.FirstSeenAt, row.FirstSeenAt, [], null, null, null);
        var trend = new ErrorGroupTrendQuery { Fingerprints = [fingerprint], From = start, To = end, Bucket = Bucket(start, end, DetailBuckets) };
        var counts = Trends(trend, await store.ErrorGroupTrendAsync(trend, cancellationToken)).GetValueOrDefault(fingerprint) ?? new long[trend.Buckets];

        var sampleEvent = stats.SampleEventId is { } id ? await EventEndpoints.FindAsync(events, id, cancellationToken) : null;
        var sampleSpan = await SampleSpanAsync(traces, stats, cancellationToken);
        row ??= StandIn(stats, sampleEvent is not null ? ErrorFingerprints.Of(sampleEvent) : sampleSpan is not null ? ErrorFingerprints.Of(sampleSpan) : null);
        return TypedResults.Ok(new ErrorGroupDetail(ToDto(row, stats, counts, now), start, end, (long)trend.Bucket.TotalSeconds, sampleEvent, sampleSpan));
    }

    /// <summary>
    /// Sets a group's status: <c>resolved</c> (occurrences after now regress it), <c>ignored</c> (for good, or until
    /// <c>ignoredUntil</c>, which must be in the future) or <c>unresolved</c>. 404 for a group the metadata doesn't have.
    /// </summary>
    private static async Task<IResult> SetStatus(
        string fingerprint, StatusInput input, HttpContext http, MetadataDbContext db, ErrorGroupTracker tracker, IAuditLog audit,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (!ErrorFingerprints.IsFingerprint(fingerprint))
        {
            return TypedResults.NotFound();
        }

        var now = time.GetUtcNow();
        var errors = new Dictionary<string, string[]>();
        if (!TryParseFilter(input.Status, out var status) || status is null)
        {
            errors["status"] = ["Use unresolved, resolved or ignored."];
        }

        if (input.IgnoredUntil is { } until && (status != ErrorGroupStatus.Ignored || until <= now))
        {
            errors["ignoredUntil"] = [status == ErrorGroupStatus.Ignored ? "Ignore until a time in the future." : "Only an ignored group has an end to it."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors, title: "Invalid status");
        }

        var group = await db.ErrorGroups.SingleOrDefaultAsync(g => g.Fingerprint == fingerprint, cancellationToken);
        if (group is null)
        {
            return TypedResults.NotFound();
        }

        group.Status = status!.Value;
        group.ResolvedAt = status == ErrorGroupStatus.Resolved ? now : group.ResolvedAt;
        group.IgnoredUntil = status == ErrorGroupStatus.Ignored ? input.IgnoredUntil : null;
        group.RegressedAt = null;
        group.StatusChangedAt = now;
        group.StatusChangedBy = http.User.GetRole() is not null ? Cut(http.User.Identity?.Name, ErrorGroup.MaxNameLength) : null;

        // The status and its audit entry are saved together.
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        await db.SaveChangesAsync(CancellationToken.None);
        var details = StatusName(group.Status)
            + (group.IgnoredUntil is { } end ? " until " + end.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "");
        await audit.RecordAsync(AuditActions.ErrorGroupStatus, Target(group), details, cancellationToken: CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        tracker.StatusChanged(group);
        return TypedResults.Ok(StatusDto(group, now));
    }

    /// <summary>Named by type and fingerprint, not message: the audit log outlives the occurrences, the message mustn't.</summary>
    private static AuditTarget Target(ErrorGroup group) => new(AuditTargets.ErrorGroup, group.Fingerprint, $"{group.Type ?? "Error"} ({group.Fingerprint})");

    private static (DateTimeOffset? From, DateTimeOffset? To) Range(DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset now, QueryLimitOptions limits, TimeProvider time)
    {
        var end = to ?? now;
        var start = from ?? end - DefaultRange;
        return start >= end || limits.CheckRange(start, end, time) is not null ? (null, null) : (start, end);
    }

    private static IResult RangeError(DateTimeOffset? from, DateTimeOffset? to, QueryLimitOptions limits, TimeProvider time)
    {
        var end = to ?? time.GetUtcNow();
        var start = from ?? end - DefaultRange;
        return start >= end
            ? TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["from"] = ["from must be before to."] }, title: "Invalid range")
            : limits.CheckRange(start, end, time)!;
    }

    private static TimeSpan Bucket(DateTimeOffset from, DateTimeOffset to, int buckets) =>
        TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((to - from).TotalSeconds / buckets)));

    private static Dictionary<string, long[]> Trends(ErrorGroupTrendQuery query, IReadOnlyList<ErrorGroupBucket> buckets)
    {
        var trends = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (var bucket in buckets)
        {
            if (!trends.TryGetValue(bucket.Fingerprint, out var counts))
            {
                trends[bucket.Fingerprint] = counts = new long[query.Buckets];
            }

            if (bucket.Index >= 0 && bucket.Index < counts.Length)
            {
                counts[bucket.Index] += bucket.Count;
            }
        }

        return trends;
    }

    private static async Task<Dictionary<string, ErrorGroup>> LoadAsync(MetadataDbContext db, List<string> fingerprints, CancellationToken cancellationToken)
    {
        var rows = new Dictionary<string, ErrorGroup>(StringComparer.Ordinal);
        foreach (var chunk in fingerprints.Chunk(500))
        {
            foreach (var row in await db.ErrorGroups.AsNoTracking().Where(g => chunk.Contains(g.Fingerprint)).ToListAsync(cancellationToken))
            {
                rows[row.Fingerprint] = row;
            }
        }

        return rows;
    }

    private static bool Matches(ErrorGroup? row, string fingerprint, string text) =>
        fingerprint.Contains(text, StringComparison.OrdinalIgnoreCase)
        || row is not null && (row.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
            || row.Type?.Contains(text, StringComparison.OrdinalIgnoreCase) == true
            || row.Culprit?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);

    private static DateTimeOffset FirstSeen(ErrorGroupStats stats, ErrorGroup? row) =>
        row is not null && row.FirstSeenAt < stats.FirstSeen ? row.FirstSeenAt : stats.FirstSeen;

    // A sample's signature, for a group the metadata doesn't have yet.
    private static async Task<ErrorSignature?> SampleSignatureAsync(
        IEventQuery events, ITraceQuery traces, ErrorGroupStats stats, CancellationToken cancellationToken)
    {
        if (stats.SampleEventId is { } id && await EventEndpoints.FindAsync(events, id, cancellationToken) is { } e)
        {
            return ErrorFingerprints.Of(e);
        }

        return await SampleSpanAsync(traces, stats, cancellationToken) is { } span ? ErrorFingerprints.Of(span) : null;
    }

    private static ErrorGroup StandIn(ErrorGroupStats stats, ErrorSignature? signature) => new()
    {
        Fingerprint = stats.Fingerprint,
        Source = signature?.Source == ErrorSource.Span || (signature is null && stats.Events == 0) ? ErrorGroupSource.Span : ErrorGroupSource.Event,
        Title = signature?.Title ?? "Error group " + stats.Fingerprint,
        Type = signature?.Type,
        Culprit = signature?.Culprit,
        FirstSeenAt = stats.FirstSeen,
        Status = ErrorGroupStatus.Unresolved,
    };

    // The most recent span occurrence, for a group of spans.
    private static async Task<Span?> SampleSpanAsync(ITraceQuery traces, ErrorGroupStats stats, CancellationToken cancellationToken)
    {
        if (stats.Count == stats.Events || stats.SampleTraceId is not { } traceId || stats.SampleSpanId is not { } spanId)
        {
            return null;
        }

        var spans = await traces.GetTraceAsync(traceId, cancellationToken: cancellationToken);
        return spans.FirstOrDefault(s => s.SpanId == spanId && s.ErrorGroup == stats.Fingerprint);
    }

    private static bool TryParseFilter(string? text, out ErrorGroupStatus? status)
    {
        status = text switch
        {
            null or "" or "unresolved" => ErrorGroupStatus.Unresolved,
            "resolved" => ErrorGroupStatus.Resolved,
            "ignored" => ErrorGroupStatus.Ignored,
            _ => null,
        };
        return status is not null || text == "all";
    }

    private static string StatusName(ErrorGroupStatus status) => status switch
    {
        ErrorGroupStatus.Resolved => "resolved",
        ErrorGroupStatus.Ignored => "ignored",
        _ => "unresolved",
    };

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static string? Cut(string? text, int length) => text is null || text.Length <= length ? text : text[..length];

    private static ErrorGroupDto ToDto(ErrorGroup row, ErrorGroupStats stats, IReadOnlyList<long> trend, DateTimeOffset now) => new(
        stats.Fingerprint,
        row.Title,
        row.Type,
        row.Culprit,
        row.Source == ErrorGroupSource.Span ? "span" : "event",
        StatusName(row.StatusAt(now)),
        row.StatusAt(now) == ErrorGroupStatus.Unresolved && row.RegressedAt is not null,
        stats.Count,
        stats.Events,
        stats.Count - stats.Events,
        FirstSeen(stats, row),
        stats.Count == 0 ? null : stats.LastSeen,
        [.. stats.Services.Take(MaxServices)],
        stats.SampleEventId,
        stats.SampleTraceId,
        stats.SampleSpanId,
        trend,
        row.ResolvedAt,
        row.IgnoredUntil,
        row.RegressedAt,
        row.StatusChangedAt,
        row.StatusChangedBy);

    private static ErrorGroupStatusDto StatusDto(ErrorGroup row, DateTimeOffset now) => new(
        row.Fingerprint, StatusName(row.StatusAt(now)), row.StatusAt(now) == ErrorGroupStatus.Unresolved && row.RegressedAt is not null,
        row.ResolvedAt, row.IgnoredUntil, row.RegressedAt, row.StatusChangedAt, row.StatusChangedBy);

    /// <param name="Status"><c>unresolved</c>, <c>resolved</c> or <c>ignored</c>.</param>
    /// <param name="IgnoredUntil">With <c>ignored</c>: when it counts as unresolved again (in the future); none for good.</param>
    public sealed record StatusInput(string? Status, DateTimeOffset? IgnoredUntil);

    /// <summary>A page of groups.</summary>
    /// <param name="BucketSeconds">The width of each trend bucket; the first starts at <paramref name="From"/>.</param>
    /// <param name="Total">Groups matching the status and text (before the limit).</param>
    /// <param name="Counts">Groups in the range by status (<c>unresolved</c>, <c>resolved</c>, <c>ignored</c>), matching the text.</param>
    /// <param name="Truncated">More groups had occurrences in the range than one list reads; these are of the most recently seen.</param>
    public sealed record ErrorGroupPage(
        IReadOnlyList<ErrorGroupDto> Groups, DateTimeOffset From, DateTimeOffset To, long BucketSeconds, int Total,
        IReadOnlyDictionary<string, int> Counts, bool Truncated);

    /// <summary>One group with its samples.</summary>
    public sealed record ErrorGroupDetail(
        ErrorGroupDto Group, DateTimeOffset From, DateTimeOffset To, long BucketSeconds, LogEvent? SampleEvent, Span? SampleSpan);

    /// <summary>A group: its metadata and its occurrences in the range.</summary>
    /// <param name="Source"><c>event</c> or <c>span</c>.</param>
    /// <param name="Status"><c>unresolved</c>, <c>resolved</c> or <c>ignored</c> (an ignore that ran out is unresolved).</param>
    /// <param name="Regressed">Unresolved because it occurred again after it was resolved.</param>
    /// <param name="FirstSeen">The first occurrence recorded (or in the range, if earlier).</param>
    /// <param name="LastSeen">The latest occurrence in the range; null without one.</param>
    /// <param name="Trend">Occurrences per bucket over the range.</param>
    public sealed record ErrorGroupDto(
        string Fingerprint,
        string Title,
        string? Type,
        string? Culprit,
        string Source,
        string Status,
        bool Regressed,
        long Count,
        long Events,
        long Spans,
        DateTimeOffset FirstSeen,
        DateTimeOffset? LastSeen,
        IReadOnlyList<string> Services,
        Guid? SampleEventId,
        string? SampleTraceId,
        string? SampleSpanId,
        IReadOnlyList<long> Trend,
        DateTimeOffset? ResolvedAt,
        DateTimeOffset? IgnoredUntil,
        DateTimeOffset? RegressedAt,
        DateTimeOffset? StatusChangedAt,
        string? StatusChangedBy);

    /// <summary>A group's status after a change.</summary>
    public sealed record ErrorGroupStatusDto(
        string Fingerprint, string Status, bool Regressed, DateTimeOffset? ResolvedAt, DateTimeOffset? IgnoredUntil, DateTimeOffset? RegressedAt,
        DateTimeOffset? StatusChangedAt, string? StatusChangedBy);
}
