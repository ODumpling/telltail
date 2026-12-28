using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core.Access;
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
/// Reads take a user or a read key (a key is never shown who changed a status: <c>statusChangedBy</c> is null); Editors
/// resolve, ignore and reopen. A caller whose access policies filter rows reads the groups with occurrences they may read,
/// counted from those and titled from the newest of them (never the stored title, of whichever occurrence came first),
/// with the status everyone shares.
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
        var errors = api.MapGroup("/errors").WithDataAccess(DataAccess.Scoped, AccessScope.ErrorGroupSources);
        errors.MapGet("", List).WithName("ListErrorGroups").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        errors.MapGet("/{fingerprint}", Get).WithName("GetErrorGroup").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        errors.MapPut("/{fingerprint}/status", SetStatus).WithName("SetErrorGroupStatus").RequireAuthorization(UserAuthentication.EditorPolicy).WithQueryLimits();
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
        HttpContext http, IErrorGroupQuery store, IEventQuery events, ITraceQuery traces, MetadataDbContext db, RequestAccessScope access,
        IOptions<QueryLimitOptions> limits, TimeProvider time,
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

        // A caller whose policies filter rows is shown a group named by a sample they may read (the stored title, type and
        // culprit are of whichever occurrence came first), and searches that name: the stored one would be a probe.
        var filtered = (await access.GetAsync(cancellationToken)).FiltersRows;
        // Searching derives the title of every candidate (one search of their samples, at most ErrorGroupSearch.DefaultLimit, on submit).
        // Span groups are named by a trace read each, at most MaxSpanStandIns: spent first on the groups the page would show
        // (of the status asked for, in the order asked for), as without q.
        Dictionary<string, ErrorGroup>? named = null;
        if (filtered && q is { Length: > 0 })
        {
            var candidates = found.Groups.OrderBy(g => filter is null || filter == StatusOf(rows.GetValueOrDefault(g.Fingerprint), now) ? 0 : 1);
            named = await StandInsAsync(events, traces, [.. Sorted(candidates, sort, g => g, g => g.FirstSeen)], start, end, now, cancellationToken);
        }

        var counts = new Dictionary<string, int> { ["unresolved"] = 0, ["resolved"] = 0, ["ignored"] = 0 };
        var matching = new List<(ErrorGroupStats Stats, ErrorGroup? Row)>();
        foreach (var stats in found.Groups)
        {
            var row = rows.GetValueOrDefault(stats.Fingerprint);
            if (q is { Length: > 0 } text
                && !(named is null ? Matches(row, stats.Fingerprint, text) : Matches(named[stats.Fingerprint].Title, stats.Fingerprint, text)))
            {
                continue;
            }

            var effective = StatusOf(row, now);
            counts[StatusName(effective)]++;
            if (filter is null || filter == effective)
            {
                matching.Add((stats, row));
            }
        }

        // A caller whose policies filter rows: first seen in what they may read, not the stored row's.
        var page = Sorted(matching.OrderBy(_ => 0), sort, g => g.Stats, g => FirstSeen(g.Stats, filtered ? null : g.Row)).Take(limit ?? DefaultLimit).ToList();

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

        var standIns = named
            ?? await StandInsAsync(events, traces, [.. page.Where(g => filtered || g.Row is null).Select(g => g.Stats)], start, end, now, cancellationToken);
        var names = ShowsNames(http);
        var groups = page.ConvertAll(g => ToDto(
            filtered ? Shown(standIns[g.Stats.Fingerprint], g.Row) : g.Row ?? standIns[g.Stats.Fingerprint],
            g.Stats, trends.GetValueOrDefault(g.Stats.Fingerprint) ?? new long[trend.Buckets], now, names));
        return TypedResults.Ok(new ErrorGroupPage(groups, start, end, (long)trend.Bucket.TotalSeconds, matching.Count, counts, found.Truncated));
    }

    /// <summary>Most span lookups (a trace read each) one list makes for titles of groups the metadata doesn't have yet.</summary>
    public const int MaxSpanStandIns = 10;

    /// <summary>
    /// Stand-in rows for groups the metadata doesn't have yet (just ingested, or their row was lost): titled from a sample.
    /// The sample events are read in one search; span samples need a trace read each, so at most
    /// <see cref="MaxSpanStandIns"/> are, and the rest are titled by fingerprint until their row is made. The samples are
    /// of the stats over <paramref name="from"/>..<paramref name="to"/>, so only that range is searched.
    /// </summary>
    private static async Task<Dictionary<string, ErrorGroup>> StandInsAsync(
        IEventQuery events, ITraceQuery traces, List<ErrorGroupStats> missing, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var standIns = new Dictionary<string, ErrorGroup>(StringComparer.Ordinal);
        if (missing.Count == 0)
        {
            return standIns;
        }

        var ids = missing.Where(s => s.SampleEventId is not null).Select(s => s.SampleEventId!.Value).Distinct().ToList();
        var samples = new Dictionary<Guid, LogEvent>();
        if (ids.Count > 0)
        {
            var span = new TextSpan(0, 0);
            var found = await events.SearchAsync(
                new EventSearch
                {
                    From = from,
                    To = to,
                    Limit = ids.Count,
                    Filter = new InList(new BuiltInProperty(BuiltIn.Id, span), [.. ids.Select(id => (Literal)new UuidLiteral(id, span))], Negated: false, span),
                },
                cancellationToken);
            foreach (var e in found)
            {
                samples.TryAdd(e.Id, e);
            }
        }

        var spanLookups = 0;
        foreach (var stats in missing)
        {
            ErrorSignature? signature = null;
            if (stats.SampleEventId is { } id && samples.TryGetValue(id, out var sample))
            {
                signature = ErrorFingerprints.Of(sample);
            }
            else if (stats.Count > stats.Events && spanLookups < MaxSpanStandIns)
            {
                spanLookups++;
                signature = await SampleSpanAsync(traces, stats, cancellationToken) is { } s ? ErrorFingerprints.Of(s) : null;
            }

            standIns[stats.Fingerprint] = StandIn(stats, signature, now);
        }

        return standIns;
    }

    // Who changed a status is shown to users only, not to read keys.
    private static bool ShowsNames(HttpContext http) => http.User.GetRole() is not null;

    /// <summary>
    /// One group over <c>from</c>..<c>to</c> (default: the last 24 hours): its counts, a trend of <see cref="DetailBuckets"/>,
    /// the most recent event (with its exception) and, for span errors, the most recent span. 404 when the group has
    /// neither a metadata row nor occurrences in the range.
    /// </summary>
    private static async Task<IResult> Get(
        string fingerprint, DateTimeOffset? from, DateTimeOffset? to, HttpContext http, IErrorGroupQuery store, IEventQuery events, ITraceQuery traces,
        MetadataDbContext db, RequestAccessScope access, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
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
        // A caller whose policies filter rows knows of a group only by an occurrence in the range they may read.
        var filtered = (await access.GetAsync(cancellationToken)).FiltersRows;
        if ((row is null || filtered) && stats is null)
        {
            return TypedResults.NotFound();
        }

        stats ??= new ErrorGroupStats(fingerprint, 0, 0, row!.FirstSeenAt, row.FirstSeenAt, [], null, null, null);
        var trend = new ErrorGroupTrendQuery { Fingerprints = [fingerprint], From = start, To = end, Bucket = Bucket(start, end, DetailBuckets) };
        var counts = Trends(trend, await store.ErrorGroupTrendAsync(trend, cancellationToken)).GetValueOrDefault(fingerprint) ?? new long[trend.Buckets];

        var sampleEvent = stats.SampleEventId is { } id ? await EventEndpoints.FindAsync(events, id, cancellationToken) : null;
        var sampleSpan = await SampleSpanAsync(traces, stats, cancellationToken);
        if (row is null || filtered)
        {
            var standIn = StandIn(stats, sampleEvent is not null ? ErrorFingerprints.Of(sampleEvent) : sampleSpan is not null ? ErrorFingerprints.Of(sampleSpan) : null, now);
            row = filtered ? Shown(standIn, row) : standIn;
        }

        return TypedResults.Ok(new ErrorGroupDetail(ToDto(row, stats, counts, now, ShowsNames(http)), start, end, (long)trend.Bucket.TotalSeconds, sampleEvent, sampleSpan));
    }

    /// <summary>
    /// Sets a group's status: <c>resolved</c> (occurrences after now regress it), <c>ignored</c> (for good, or until
    /// <c>ignoredUntil</c>, which must be in the future) or <c>unresolved</c>. A group with occurrences in storage that the
    /// metadata doesn't have yet (ingest is acknowledged before its group's row is made, and a full queue drops some) gets
    /// its row first, from a sample; 404 for a group with neither.
    /// </summary>
    private static async Task<IResult> SetStatus(
        string fingerprint, StatusInput input, HttpContext http, MetadataDbContext db, ErrorGroupTracker tracker, IAuditLog audit,
        IErrorGroupQuery store, StoreReads reads, RequestAccessScope access, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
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

        // A group the metadata doesn't have yet gets its row from storage. One an Editor whose policies filter rows has no
        // occurrence of they may read (over Query:MaxRange) isn't theirs to change: a 404, whether stored or not.
        var group = await db.ErrorGroups.SingleOrDefaultAsync(g => g.Fingerprint == fingerprint, cancellationToken);
        var scope = await access.GetAsync(cancellationToken);
        if (group is null || scope.FiltersRows)
        {
            // What reads every occurrence on the caller's behalf reads as for them (RestrictedReads): no archived segment, else
            // uncharged, so a refusal can't tell how much archived data their scope leaves out.
            using var restricted = RestrictedReads.EnterFor(scope);
            if (await RecentAsync(fingerprint, store, limits.Value, now, cancellationToken) is not { } stats)
            {
                return TypedResults.NotFound();
            }

            // The row is the group's, not the caller's view of it: made from every occurrence (the answer shows none of it).
            if (group is null && scope.IsRestricted)
            {
                stats = await RecentAsync(fingerprint, reads.ErrorGroups, limits.Value, now, cancellationToken) ?? stats;
            }

            group ??= await MakeRowAsync(stats, db, reads.Events, reads.Traces, now, time, cancellationToken);
        }

        if (group is null)
        {
            return TypedResults.NotFound();
        }

        group.Status = status!.Value;
        group.ResolvedAt = status == ErrorGroupStatus.Resolved ? now : group.ResolvedAt;
        group.IgnoredUntil = status == ErrorGroupStatus.Ignored ? input.IgnoredUntil : null;
        group.RegressedAt = null;

        // Changed now, after any storage reads: other nodes read status changes by this time.
        group.StatusChangedAt = time.GetUtcNow();
        group.StatusChangedBy = http.User.GetRole() is not null ? Cut(http.User.GetUserName(), ErrorGroup.MaxNameLength) : null;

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

    /// <summary>
    /// A group's occurrences in storage (over <c>Query:MaxRange</c>, else all time) the caller may read; null without any.
    /// Without a <c>Query:MaxRange</c> this reads the group's whole history: for each status change by an Editor whose rows
    /// are filtered, as for any change of a group without a row (rare, and one fingerprint: indexed on ClickHouse).
    /// </summary>
    private static async Task<ErrorGroupStats?> RecentAsync(
        string fingerprint, IErrorGroupQuery store, QueryLimitOptions limits, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var search = new ErrorGroupSearch
        {
            From = limits.MaxRange is { } range ? now - range : DateTimeOffset.UnixEpoch,
            To = now.AddDays(1),
            Fingerprints = [fingerprint],
            Limit = 1,
        };
        return (await store.ListErrorGroupsAsync(search, cancellationToken)).Groups.SingleOrDefault();
    }

    /// <summary>
    /// The row of a group the metadata doesn't have, made from its most recent occurrence (<paramref name="stats"/>, from
    /// <see cref="RecentAsync"/>), tracked by <paramref name="db"/>. Made by the tracker or another node meanwhile, that one
    /// is read instead.
    /// </summary>
    private static async Task<ErrorGroup?> MakeRowAsync(
        ErrorGroupStats stats, MetadataDbContext db, IEventQuery events, ITraceQuery traces, DateTimeOffset now, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var fingerprint = stats.Fingerprint;
        var row = StandIn(stats, await SampleSignatureAsync(events, traces, stats, cancellationToken), now);

        // Made now, after the storage reads: alerts read new groups up to a settle window before now.
        row.CreatedAt = time.GetUtcNow();
        db.ErrorGroups.Add(row);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            return row;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return await db.ErrorGroups.SingleOrDefaultAsync(g => g.Fingerprint == fingerprint, CancellationToken.None);
        }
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

    private static bool Matches(string title, string fingerprint, string text) =>
        fingerprint.Contains(text, StringComparison.OrdinalIgnoreCase) || title.Contains(text, StringComparison.OrdinalIgnoreCase);

    // What a caller whose policies filter rows is shown of a group: named, and first seen, by what they may read
    // (standIn), with the status everyone shares (row's).
    private static ErrorGroup Shown(ErrorGroup standIn, ErrorGroup? row)
    {
        if (row is not null)
        {
            standIn.Status = row.Status;
            standIn.ResolvedAt = row.ResolvedAt;
            standIn.IgnoredUntil = row.IgnoredUntil;
            standIn.RegressedAt = row.RegressedAt;
            standIn.StatusChangedAt = row.StatusChangedAt;
            standIn.StatusChangedBy = row.StatusChangedBy;
        }

        return standIn;
    }

    private static DateTimeOffset FirstSeen(ErrorGroupStats stats, ErrorGroup? row) =>
        row is not null && row.FirstSeenAt < stats.FirstSeen ? row.FirstSeenAt : stats.FirstSeen;

    // In the order asked for, after what groups are ordered by already: count, first seen (as firstSeen gives it) or, by
    // default, as the store lists them (last seen).
    private static IEnumerable<T> Sorted<T>(IOrderedEnumerable<T> groups, string? sort, Func<T, ErrorGroupStats> stats, Func<T, DateTimeOffset> firstSeen) => sort switch
    {
        "count" => groups.ThenByDescending(g => stats(g).Count).ThenByDescending(g => stats(g).LastSeen),
        "firstSeen" => groups.ThenByDescending(firstSeen).ThenByDescending(g => stats(g).LastSeen),
        _ => groups,
    };

    private static ErrorGroupStatus StatusOf(ErrorGroup? row, DateTimeOffset now) => row?.StatusAt(now) ?? ErrorGroupStatus.Unresolved;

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

    // A row for a group the metadata doesn't have: from a sample's signature (cut as the tracker cuts it), else titled by
    // fingerprint.
    private static ErrorGroup StandIn(ErrorGroupStats stats, ErrorSignature? signature, DateTimeOffset now)
    {
        if (signature is not null)
        {
            var row = ErrorGroupTracker.Row(signature, stats.FirstSeen, now);
            row.Fingerprint = stats.Fingerprint;
            return row;
        }

        return new()
        {
            Fingerprint = stats.Fingerprint,
            Source = stats.Events == 0 ? ErrorGroupSource.Span : ErrorGroupSource.Event,
            Title = "Error group " + stats.Fingerprint,
            FirstSeenAt = stats.FirstSeen,
            CreatedAt = now,
            Status = ErrorGroupStatus.Unresolved,
        };
    }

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

    private static ErrorGroupDto ToDto(ErrorGroup row, ErrorGroupStats stats, IReadOnlyList<long> trend, DateTimeOffset now, bool names) => new(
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
        names ? row.StatusChangedBy : null);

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
    /// <param name="StatusChangedBy">Who last set the status; null for a regression, with sign-in off, and for a read key.</param>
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
