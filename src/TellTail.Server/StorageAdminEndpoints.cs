using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Query;
using TellTail.Query.Sql;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Storage administration: <c>/api/admin/storage</c>, with the last retention pass (readable by every role), and
/// <c>/api/admin/storage/usage</c>, what fills the store (Admin).
/// </summary>
public static class StorageAdminEndpoints
{
    /// <summary>Range a usage breakdown covers when the request gives no <c>from</c>.</summary>
    public static readonly TimeSpan DefaultUsageRange = TimeSpan.FromHours(24);

    /// <summary>Most buckets a <c>by=time</c> breakdown picks its bucket width for.</summary>
    public const int MaxTrendBuckets = 120;

    // Bucket widths a trend picks from: the narrowest that fits MaxTrendBuckets (the Events histogram's steps).
    private static readonly TimeSpan[] TrendSteps =
    [
        .. new[] { 1, 2, 5, 10, 15, 30 }.Select(n => TimeSpan.FromSeconds(n)),
        .. new[] { 1, 2, 5, 10, 15, 30 }.Select(n => TimeSpan.FromMinutes(n)),
        .. new[] { 1, 2, 3, 6, 12 }.Select(n => TimeSpan.FromHours(n)),
        .. new[] { 1, 2, 7, 14, 30, 90, 180, 366 }.Select(n => TimeSpan.FromDays(n)),
    ];

    private static readonly Dictionary<string, UsageGroup> UsageGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["service"] = UsageGroup.Service,
        ["level"] = UsageGroup.Level,
        ["eventType"] = UsageGroup.EventType,
        ["signal"] = UsageGroup.Filter,
        ["time"] = UsageGroup.Time,
    };

    // The name a response echoes for each group, whatever the request's casing.
    private static readonly Dictionary<UsageGroup, string> UsageGroupNames = UsageGroups.ToDictionary(p => p.Value, p => p.Key);

    public static RouteGroupBuilder MapStorageAdminEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/admin/storage", GetStorage).WithName("GetStorage").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.Unrestricted);
        api.MapGet("/admin/storage/usage", GetUsage).WithName("GetStorageUsage").RequireAuthorization(UserAuthentication.AdminPolicy).WithQueryLimits();
        return api;
    }

    /// <summary>
    /// Events and their estimated bytes (<see cref="SqlTranslator.EventBytes"/>) from <c>from</c> (inclusive, default
    /// <see cref="DefaultUsageRange"/>, or <c>Query:MaxRange</c> when shorter, before <c>to</c>) to <c>to</c> (exclusive, default now), <c>by</c> <c>service</c>,
    /// <c>level</c>, <c>eventType</c> (the <c>top</c> largest, by <c>sort</c> <c>bytes</c> or <c>events</c>, plus the
    /// rest as <c>other</c>), <c>signal</c> (each saved signal: they may overlap) or <c>time</c> (buckets of a width
    /// picked for the range). <c>bytes=false</c> counts events only (every byte count 0; groups rank by events), a
    /// lighter scan. <c>Query:*</c> limits apply.
    /// </summary>
    private static async Task<IResult> GetUsage(
        string? by, DateTimeOffset? from, DateTimeOffset? to, int? top, string? sort, bool? bytes, IEventQuery events, SignalService signals,
        IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var group = UsageGroup.Service;
        if (by is null || !UsageGroups.TryGetValue(by, out group))
        {
            errors["by"] = ["Use service, level, eventType, signal or time."];
        }

        if (sort is not null && !sort.Equals("bytes", StringComparison.OrdinalIgnoreCase) && !sort.Equals("events", StringComparison.OrdinalIgnoreCase))
        {
            errors["sort"] = ["Use bytes or events."];
        }
        else if (bytes == false && "bytes".Equals(sort, StringComparison.OrdinalIgnoreCase))
        {
            errors["sort"] = ["Ranking by bytes needs them: drop bytes=false or sort by events."];
        }

        if (top is < 1 or > EventUsageQuery.MaxTop)
        {
            errors["top"] = [$"Use 1 to {EventUsageQuery.MaxTop}."];
        }

        var end = to ?? time.GetUtcNow();
        var start = from ?? end - (limits.Value.MaxRange is { } max && max < DefaultUsageRange ? max : DefaultUsageRange);
        if (start >= end)
        {
            errors["from"] = ["from must be before to."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (limits.Value.CheckRange(start, end, time) is { } tooWide)
        {
            return tooWide;
        }

        var query = new EventUsageQuery
        {
            By = group,
            From = start,
            To = end,
            Top = top ?? EventUsageQuery.DefaultTop,
            ByEvents = bytes == false || "events".Equals(sort, StringComparison.OrdinalIgnoreCase),
            IncludeBytes = bytes != false,
            Now = time.GetUtcNow(),
        };

        var name = UsageGroupNames[group];
        if (group == UsageGroup.Time)
        {
            var bucket = TrendBucket(start, end);
            var trend = await events.UsageAsync(query with { Bucket = bucket }, cancellationToken);
            return TypedResults.Ok(new StorageUsageDto(
                name, start, end, trend.Total, [.. trend.Rows.Select(r => new UsageGroupDto(r.Key, null, r.Events, r.Bytes))], null,
                (long)bucket.TotalMilliseconds));
        }

        if (group == UsageGroup.Filter)
        {
            // Signals in their list order (by title); ones whose filter no longer parses, and any past the caps (on signals,
            // on their filters' text with the computed field definitions they use written out, and on their terms, as for
            // signals selected together: SignalFilter.MaxCombinedSize), which keep the query within the size a store takes,
            // are skipped, and past what their values take as sent to a store (SignalFilter.MaxSignalValues, as for signals
            // selected together; the text cap leaves it unreached by every shape measured, SignalFilterTests). That is
            // measured last, by a walk's bound, translating a filter only when the bound passes what is left.
            var computed = await signals.ComputedFieldsAsync(cancellationToken);
            var counted = new List<Signal>();
            var filters = new List<Predicate>();
            var (skipped, text, terms, values) = (0, 0, 0, 0L);
            foreach (var signal in await signals.ListAsync(cancellationToken))
            {
                Predicate filter;
                try
                {
                    filter = TqlParser.Parse(signal.Filter, computed: computed);
                }
                catch (TqlException)
                {
                    skipped++;
                    continue;
                }

                var length = signal.Filter.Length + computed.Expansion(signal.Filter);
                var size = filter.Size();
                if (filters.Count == EventUsageQuery.MaxFilters || text + length > EventUsageQuery.MaxFilterText
                    || terms + size > SignalFilter.MaxCombinedSize)
                {
                    skipped++;
                    continue;
                }

                var sent = SignalFilter.ValuesLength(filter, SignalFilter.MaxSignalValues - values);
                if (values + sent > SignalFilter.MaxSignalValues)
                {
                    skipped++;
                    continue;
                }

                counted.Add(signal);
                filters.Add(filter);
                text += length;
                terms += size;
                values += sent;
            }

            // Nothing to count: no scan (the total stays 0).
            if (filters.Count == 0)
            {
                return TypedResults.Ok(new StorageUsageDto(name, start, end, new UsageAmount(0, 0), [], null, null) { Skipped = skipped });
            }

            var matched = await events.UsageAsync(query with { Filters = filters }, cancellationToken);
            var rows = matched.Rows
                .Select(r => (Signal: counted[(int)r.Key!], Row: r))
                .OrderByDescending(m => query.ByEvents ? m.Row.Events : m.Row.Bytes)
                .ThenByDescending(m => query.ByEvents ? m.Row.Bytes : m.Row.Events)
                .Select(m => new UsageGroupDto(m.Signal.Id, m.Signal.Title, m.Row.Events, m.Row.Bytes))
                .ToList();
            return TypedResults.Ok(new StorageUsageDto(name, start, end, matched.Total, rows, null, null) { Skipped = skipped });
        }

        var usage = await events.UsageAsync(query, cancellationToken);
        var shown = usage.Rows.Select(r => new UsageGroupDto(r.Key, r.Label, r.Events, r.Bytes)).ToList();
        var other = usage.Groups > shown.Count
            ? new UsageOtherDto(
                usage.Groups - shown.Count,
                Math.Max(0, usage.Total.Events - shown.Sum(r => r.Events)),
                Math.Max(0, usage.Total.Bytes - shown.Sum(r => r.Bytes)))
            : null;
        return TypedResults.Ok(new StorageUsageDto(name, start, end, usage.Total, shown, other, null));
    }

    /// <summary>The narrowest trend step that covers [<paramref name="from"/>, <paramref name="to"/>) in at most <see cref="MaxTrendBuckets"/> aligned buckets.</summary>
    public static TimeSpan TrendBucket(DateTimeOffset from, DateTimeOffset to)
    {
        long Buckets(TimeSpan width)
        {
            var ms = (long)width.TotalMilliseconds;
            var (first, last) = (from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds());
            return (long)Math.Ceiling(last / (double)ms) - (long)Math.Floor(first / (double)ms);
        }

        return TrendSteps.FirstOrDefault(s => Buckets(s) <= MaxTrendBuckets, TrendSteps[^1]);
    }

    // Exactly one store is registered (Storage:Provider). ClickHouse reports its events, spans, metric points and profile samples tables as totals.
    private static async Task<IResult> GetStorage(
        [FromServices] DuckDbEventStore? embedded, [FromServices] ClickHouseEventStore? clickHouse, RetentionRunner retention,
        CancellationToken cancellationToken)
    {
        if (embedded is null)
        {
            var (rows, bytes) = await clickHouse!.GetUsageAsync(cancellationToken);
            var (spanRows, spanBytes) = await clickHouse.GetSpanUsageAsync(cancellationToken);
            var (metricRows, metricBytes) = await clickHouse.GetMetricUsageAsync(cancellationToken);
            var (profileRows, profileBytes) = await clickHouse.GetProfileUsageAsync(cancellationToken);
            return TypedResults.Ok(new StorageDto(rows, bytes + spanBytes + metricBytes + profileBytes, 0, 0, 0, 0, 0, [], retention.LastRun)
            {
                Spans = new SpanStorageDto(spanRows, spanBytes, 0, 0, 0, 0, []),
                Metrics = new MetricStorageDto(metricRows, metricBytes, 0, 0, 0, 0, []),
                Profiles = new ProfileStorageDto(profileRows, profileBytes, 0, 0, 0, 0, []),
            });
        }

        var usage = await embedded.GetUsageAsync(cancellationToken);
        var spanSegments = usage.SpanSegments ?? [];
        var metricSegments = usage.MetricSegments ?? [];
        var profileSegments = usage.ProfileSegments ?? [];
        return TypedResults.Ok(new StorageDto(
            usage.TotalRows,
            usage.TotalBytes,
            usage.HotRows,
            usage.HotBytes,
            usage.Segments.Count,
            usage.SegmentRows,
            usage.SegmentBytes,
            usage.Segments,
            retention.LastRun)
        {
            SidecarBytes = usage.SidecarBytes,
            RollupBytes = usage.RollupSegmentBytes,
            Spans = new SpanStorageDto(
                usage.TotalSpanRows, usage.SpanSegmentBytes + usage.SpanSidecarBytes, usage.SpanHotRows, spanSegments.Count, usage.SpanSegmentRows,
                usage.SpanSegmentBytes, spanSegments)
            {
                SidecarBytes = usage.SpanSidecarBytes,
            },
            Metrics = new MetricStorageDto(
                usage.TotalMetricRows, usage.MetricSegmentBytes + usage.MetricSidecarBytes, usage.MetricHotRows, metricSegments.Count, usage.MetricSegmentRows,
                usage.MetricSegmentBytes, metricSegments)
            {
                SidecarBytes = usage.MetricSidecarBytes,
            },
            Profiles = new ProfileStorageDto(
                usage.TotalProfileRows, usage.ProfileSegmentBytes + usage.ProfileSidecarBytes, usage.ProfileHotRows, profileSegments.Count,
                usage.ProfileSegmentRows, usage.ProfileSegmentBytes, profileSegments)
            {
                SidecarBytes = usage.ProfileSidecarBytes,
                MissingFramesFiles = usage.ProfileFramesMissing,
                CutSegmentCount = usage.CutProfileSegmentCount,
                CutSegmentBytes = usage.CutProfileSegmentBytes,
            },
        });
    }

    /// <param name="TotalRows">Events, hot and sealed.</param>
    /// <param name="TotalBytes">Everything on disk: the hot database (events, spans, metric points, profile samples, rollup buckets, catalog) and every segment file, with its sidecar files, rollup segment files too.</param>
    /// <param name="SegmentBytes">Event segment files, without their sidecar files (<see cref="SidecarBytes"/>).</param>
    public sealed record StorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        long HotBytes,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments,
        RetentionRun? LastRetentionRun)
    {
        /// <summary>Embedded: the event segments' sidecar files (token filters), in bytes, beside <c>SegmentBytes</c>.</summary>
        public long SidecarBytes { get; init; }

        /// <summary>Embedded: rollup segment files (rollup buckets sealed out of the hot database), in bytes, in <c>TotalBytes</c>.</summary>
        public long RollupBytes { get; init; }

        public SpanStorageDto Spans { get; init; } = new(0, 0, 0, 0, 0, 0, []);

        public MetricStorageDto Metrics { get; init; } = new(0, 0, 0, 0, 0, 0, []);

        /// <summary>Profile samples, like <see cref="Metrics"/>.</summary>
        public ProfileStorageDto Profiles { get; init; } = new(0, 0, 0, 0, 0, 0, []);
    }

    /// <summary>Spans: hot rows (embedded; their bytes are in the hot database) and span segments.</summary>
    /// <param name="TotalBytes">Span segment files with their sidecar files (embedded) or the spans table (ClickHouse).</param>
    /// <param name="SegmentBytes">Span segment files, without their sidecar files.</param>
    public sealed record SpanStorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments)
    {
        /// <summary>Embedded: the span segments' sidecar files (trace id filters, written as they are archived), in bytes.</summary>
        public long SidecarBytes { get; init; }
    }

    /// <summary>Metric data points: hot rows (embedded; their bytes are in the hot database) and metric segments.</summary>
    /// <param name="TotalBytes">Metric segment files with their sidecar files (embedded) or the metric points table (ClickHouse).</param>
    /// <param name="SegmentBytes">Metric segment files, without their sidecar files.</param>
    public sealed record MetricStorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments)
    {
        /// <summary>Embedded: the metric segments' sidecar files, in bytes (none so far).</summary>
        public long SidecarBytes { get; init; }
    }

    /// <summary>Profile samples: hot rows (embedded; their bytes are in the hot database) and profile segments.</summary>
    /// <param name="TotalBytes">Profile segment files with their frames files (embedded) or the profile samples table (ClickHouse).</param>
    /// <param name="SegmentBytes">Profile segment files, without their frames files.</param>
    public sealed record ProfileStorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments)
    {
        /// <summary>Embedded: the profile segments' frames files, in bytes.</summary>
        public long SidecarBytes { get; init; }

        /// <summary>
        /// Embedded: the frames files (the names of their stacks' frame ids; paths relative to the data folder) of profile
        /// segments that are missing, deleted by hand: those segments' frames read as unknown until each is restored.
        /// </summary>
        public IReadOnlyList<string> MissingFramesFiles { get; init; } = [];

        /// <summary>
        /// Embedded: the profile segments written in row groups cut below DuckDB's default for their deep stacks
        /// (<see cref="SegmentInfo.RowGroupRows"/>), which can make them larger; segments cataloged before this was recorded
        /// don't count.
        /// </summary>
        public int CutSegmentCount { get; init; }

        /// <summary>Embedded: those segments' files, in bytes, without their frames files (part of <c>SegmentBytes</c>).</summary>
        public long CutSegmentBytes { get; init; }
    }

    /// <summary>A usage breakdown (<c>GET /api/admin/storage/usage</c>).</summary>
    /// <param name="Total">Every event in the range.</param>
    /// <param name="Groups">The largest groups; time: every bucket with events, oldest first; signals: every signal counted.</param>
    /// <param name="Other">The groups past <c>top</c> together (service, level, event type), or null when none are.</param>
    /// <param name="BucketMs">For <c>by=time</c>: the bucket width.</param>
    public sealed record StorageUsageDto(
        string By, DateTimeOffset From, DateTimeOffset To, UsageAmount Total, IReadOnlyList<UsageGroupDto> Groups,
        UsageOtherDto? Other, long? BucketMs)
    {
        /// <summary>
        /// For <c>by=signal</c>: signals not counted (their filter no longer parses, or past the first 50 or the first
        /// 32,000 characters of filters).
        /// </summary>
        public int Skipped { get; init; }
    }

    /// <summary>
    /// One group: <paramref name="Key"/> is the service or level (null: events without a service), the event type
    /// (a number), the bucket start, or the signal id; <paramref name="Label"/> a message template of the event type,
    /// or the signal's title.
    /// </summary>
    public sealed record UsageGroupDto(object? Key, string? Label, long Events, long Bytes);

    /// <param name="Groups">How many groups this stands for.</param>
    public sealed record UsageOtherDto(int Groups, long Events, long Bytes);
}
