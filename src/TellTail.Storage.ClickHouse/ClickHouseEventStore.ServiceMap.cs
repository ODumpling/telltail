using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

// The service map: one pass over the spans of the lookup window, no join (see GetServiceMapAsync).
public sealed partial class ClickHouseEventStore
{
    // The kinds of span that make a call, and that answer one.
    private const string Calling = $"'{SpanKinds.Client}', '{SpanKinds.Producer}'";
    private const string Receiving = $"'{SpanKinds.Server}', '{SpanKinds.Consumer}'";

    /// <summary>
    /// Past this many bytes, the service map's aggregations and its window's sort spill to disk rather than
    /// hold every span of the window in memory (the sort's limit is shared across its streams, and it spills whatever
    /// the server's free memory). Settable so tests run the spilling paths on a few spans.
    /// </summary>
    internal long ServiceMapSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// Tests: makes the service map's and service performance's aggregations two-level whatever their size. ClickHouse
    /// spills only a two-level aggregation, which a few spans never become, so the spill settings alone don't spill them.
    /// </summary>
    internal bool ForceTwoLevelAggregation { get; set; }

    /// <summary>
    /// The setting that makes the service map's window sort spill at its byte limit alone (see
    /// <see cref="GetServiceMapAsync"/>). A server before ClickHouse 24.12 doesn't know it, and a settings profile may
    /// forbid changing it: such a server rejects the query, which then runs again without it.
    /// </summary>
    internal const string SortRatioSetting = "max_bytes_ratio_before_external_sort";

    /// <summary>
    /// How long the service map leaves out <see cref="SortRatioSetting"/> after the server rejected it, before sending it
    /// again: an upgrade, a changed profile or another replica may take it by then. (Behind a load balancer over servers
    /// of mixed versions, one rejection leaves it out on every replica for that long.)
    /// </summary>
    internal static readonly TimeSpan SortRatioRetryAfter = TimeSpan.FromMinutes(5);

    // The server errors that reject a query's setting, when they name it: UNKNOWN_SETTING (a server before 24.12),
    // SETTING_CONSTRAINT_VIOLATION (a profile's const or readonly, min, max or disallowed values) and READONLY (a readonly
    // user, or a profile that doesn't let this source set it; a readonly user whose profile makes the map's other settings
    // changeable in readonly mode is rejected for this one alone, and the map runs without it).
    private static readonly int[] SettingRejections = [115, 452, 164];

    // An UNKNOWN_SETTING error ends with the settings its name is close to ("Maybe you meant [...]"), which may name this
    // one when the unknown setting is another.
    private const string SettingHint = "Maybe you meant";

    // When (Time's timestamp) the server last rejected SortRatioSetting, or NeverRejected. A monotonic timestamp: a wall
    // clock set back would leave the setting out for as much longer.
    private const long NeverRejected = long.MinValue;
    private long _sortRatioRejectedAt = NeverRejected;

    /// <summary>Tests: the clock (its monotonic timestamps) that times <see cref="SortRatioRetryAfter"/>.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    private bool SendsSortRatio()
    {
        var rejectedAt = Interlocked.Read(ref _sortRatioRejectedAt);
        return rejectedAt == NeverRejected || Time.GetElapsedTime(rejectedAt) >= SortRatioRetryAfter;
    }

    // Whether a rejection names SortRatioSetting itself, not a setting whose name starts with it, before any hint.
    private static bool RejectsSortRatio(ClickHouseServerException e)
    {
        var message = e.Message;
        var hint = message.IndexOf(SettingHint, StringComparison.Ordinal);
        return SettingRejections.Contains(e.ErrorCode) && SortRatioName().IsMatch(hint < 0 ? message : message[..hint]);
    }

    [GeneratedRegex($"(?<![A-Za-z0-9_]){SortRatioSetting}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex SortRatioName();

    // The settings that make an aggregation two-level from its first key when ForceTwoLevelAggregation is set.
    private void AddTwoLevelAggregation(Dictionary<string, object> settings)
    {
        if (ForceTwoLevelAggregation)
        {
            settings["group_by_two_level_threshold"] = 1;
            settings["group_by_two_level_threshold_bytes"] = 1;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Each span once (the first copy, as <see cref="GetTraceAsync"/>: a GROUP BY rather than a sort). Instead of joining
    /// spans to their parents (a hash join holds one side in memory), each span is read twice, keyed by its own id and by
    /// its parent's, and a window over (trace, key) gives a child its parent's service and kind, and a span what its
    /// children are. A call named only by its address takes the <c>peer.service</c> of the client or producer span around
    /// it, and a call without a service that span's service, which only the call's row under its parent's key sees (the
    /// call itself is decided under its own key): the aggregation that gathers the calls by edge (into quantile states)
    /// keeps each such call apart with that row, by its span, rather than a second sort. (Splitting those calls off with
    /// a UNION ALL would read and sort the spans twice: ClickHouse runs a subquery once per reference.) The aggregations
    /// and the window's sort spill to disk past <see cref="ServiceMapSpillBytes"/>; the query is killed on cancel.
    /// </remarks>
    public async Task<ServiceMap> GetServiceMapAsync(ServiceMapQuery query, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var range = TimeConditions(query.From, query.To, parameters, "start");
        var (windowFrom, windowTo) = query.LookupWindow;
        // The lookup window is clamped to the stored range (StoredMicroseconds), so its bounds always prune partitions.
        parameters.AddParameter("window_from", StoredMicroseconds(windowFrom));
        parameters.AddParameter("window_to", StoredMicroseconds(windowTo));

        var dialect = ClickHouseDialect.Instance;
        string Attribute(string name)
        {
            var parameter = "attr_" + parameters.Count;
            parameters.AddParameter(parameter, dialect.JsonMember(name));
            return $"nullIf({dialect.JsonMemberString("attributes", dialect.Parameter(parameter, SqlType.String))}, '')";
        }

        // Of a client or producer span: what it calls when nothing it calls sends spans (ServiceMapQuery).
        string Outgoing(params string[] names) =>
            $"if(kind IN ({Calling}), coalesce({string.Join(", ", names.Select(Attribute))}), NULL)";

        // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query.
        // LIMIT BY takes its length as written (a number computed here, never request text).
        // copy: the first copy's (parent, service, duration, status, in range, peer, db, messaging, address, kind); a
        // span that names itself as its parent has none. Service and kind are cast to plain strings (not LowCardinality)
        // for the window's aggregates and the comparisons on them. The query is kept small to analyse (over few spans,
        // analysing it takes longer than running it): what a span calls, of which kind and whether it is renamable are
        // worked out once, below the window, and the calls are gathered in the subquery that picks them.
        var sql =
            $$"""
            SELECT is_edge, if(is_edge, call_source, NULL) AS edge_source, call_target, call_kind,
                   sum(call_requests) AS requests,
                   sum(call_errors) AS errors,
                   quantilesExactInclusiveMerge(0.5, 0.95, 0.99)(call_durations) AS latency
            FROM (
                -- Part 0: entry spans. Part 1: under a span's own key, a call to something that sends no spans; under its
                -- parent's key (its hint row: part 1, is_child 1), what the span around a renamable call names: the
                -- service it calls (peer.service, for a call named only by its address that has no service or is in the
                -- parent's) and the service it is in (for a call without one). Each edge's calls, a renamable one apart
                -- (rename_key) with its hint row; a hint whose span is no call is dropped. Every column here is a
                -- grouping key, an aggregate or made of them: the hint condition is written into each aggregate.
                SELECT if(part = 0, is_child = 1 AND parent_found = 1, true) AS has_source,
                       if(part = 0, parent_service, span_service) AS row_source,
                       if(part = 0, span_service, span_target) AS row_target,
                       if(part = 0, '{{ServiceMapNodeKinds.Service}}', target_kind) AS row_kind,
                       if(part = 1 AND renamable, concat(trace_id, ':', span_id), '') AS rename_key,
                       anyIf(parent_service, part = 1 AND is_child = 1) AS hint_service,
                       anyIf(parent_peer, part = 1 AND is_child = 1 AND target_kind = '{{ServiceMapNodeKinds.External}}'
                                          AND (isNull(span_service) OR ifNull(parent_service = span_service, 0))) AS hint_peer,
                       coalesce(row_source, hint_service) AS call_source,
                       coalesce(hint_peer, row_target) AS call_target,
                       if(isNotNull(hint_peer), '{{ServiceMapNodeKinds.Service}}', row_kind) AS call_kind,
                       countIf(part = 0 OR is_child = 0) AS call_requests,
                       countIf((part = 0 OR is_child = 0) AND span_status = '{{SpanStatuses.Error}}') AS call_errors,
                       quantilesExactInclusiveStateIf(0.5, 0.95, 0.99)(toFloat64(span_duration), part = 0 OR is_child = 0) AS call_durations
                FROM (
                    SELECT trace_id, span_id, is_child, parent_id, span_service, span_duration, span_status, in_range,
                           span_target, target_kind, renamable, receiving,
                           max(1 - is_child) OVER w AS parent_found,
                           max(if(is_child = 0, span_service, NULL)) OVER w AS parent_service,
                           max(is_child = 0 AND calling) OVER w AS parent_calling,
                           max(if(is_child = 0, peer, NULL)) OVER w AS parent_peer,
                           -- Of a span's children: whether one answers a call (a server or consumer span) or makes one to a
                           -- target it names (a client or producer span naming none hides no call around it); and their least
                           -- and greatest service and whether one answering a call has none, which tell in the same sort
                           -- whether one is in another service (a child without a service answering no call, such as a DNS
                           -- lookup, is in none).
                           max(is_child = 1 AND (receiving OR isNotNull(span_target))) OVER w AS call_child,
                           min(if(is_child = 1, span_service, NULL)) OVER w AS child_service_min,
                           max(if(is_child = 1, span_service, NULL)) OVER w AS child_service_max,
                           max(is_child = 1 AND isNull(span_service) AND receiving) OVER w AS child_without_service
                    FROM (
                        -- What a client or producer span calls (span_target, of target_kind), and whether a span around it
                        -- may rename the call (renamable: one with a parent, named only by its address or without a service).
                        SELECT trace_id, span_id, tupleElement(copy, 1) AS parent_id, CAST(tupleElement(copy, 2) AS Nullable(String)) AS span_service,
                               tupleElement(copy, 3) AS span_duration, tupleElement(copy, 4) AS span_status,
                               tupleElement(copy, 5) AS in_range, tupleElement(copy, 6) AS peer, tupleElement(copy, 7) AS db,
                               tupleElement(copy, 8) AS messaging,
                               coalesce(peer, db, messaging, tupleElement(copy, 9)) AS span_target,
                               multiIf(isNotNull(peer), '{{ServiceMapNodeKinds.Service}}',
                                       isNotNull(db), '{{ServiceMapNodeKinds.Database}}',
                                       isNotNull(messaging), '{{ServiceMapNodeKinds.Messaging}}',
                                       '{{ServiceMapNodeKinds.External}}') AS target_kind,
                               isNotNull(parent_id) AND isNotNull(span_target)
                                   AND (target_kind = '{{ServiceMapNodeKinds.External}}' OR isNull(span_service)) AS renamable,
                               CAST(tupleElement(copy, 10) AS String) AS span_kind,
                               span_kind IN ({{Calling}}) AS calling, span_kind IN ({{Receiving}}) AS receiving,
                               is_child, if(is_child = 1, parent_id, span_id) AS link_id
                        FROM (
                            SELECT trace_id, span_id,
                                   argMin(
                                       tuple(nullIf(parent_span_id, span_id), service, duration_ns, status, {{(range.Count == 0 ? "true" : string.Join(" AND ", range))}},
                                             {{Outgoing("peer.service")}},
                                             {{Outgoing("db.system.name", "db.system")}},
                                             {{Outgoing("messaging.system")}},
                                             {{Outgoing("server.address", "net.peer.name")}},
                                             kind),
                                       tuple(ingested_at, start, duration_ns, status, isNull(parent_span_id), ifNull(parent_span_id, ''),
                                             name, isNull(service), ifNull(service, ''))) AS copy
                            FROM spans
                            WHERE start >= {window_from:DateTime64(9, 'UTC')} AND start < {window_to:DateTime64(9, 'UTC')}
                            GROUP BY trace_id, span_id
                        )
                        ARRAY JOIN [0, 1] AS is_child
                        WHERE is_child = 0 OR parent_id IS NOT NULL
                    )
                    WINDOW w AS (PARTITION BY trace_id, link_id)
                )
                ARRAY JOIN [0, 1] AS part
                WHERE in_range AND if(part = 0,
                    -- An entry span: a root; or a child whose parent isn't stored, is in another service (a span without a
                    -- service is in none unless it answers a call), or is the client or producer span calling this server
                    -- or consumer span (a call within the service).
                    if(is_child = 1,
                       parent_found = 0
                           OR (coalesce(parent_service != span_service, isNull(parent_service) != isNull(span_service))
                               AND (isNotNull(span_service) OR receiving))
                           OR (receiving AND parent_calling),
                       parent_id IS NULL),
                    -- A call to something that sends no spans: a client or producer span none of whose children answers a
                    -- call, makes one to a target it names or is in another service (internal children in its own service,
                    -- such as a connection, and calls naming no target leave the call standing). Or its hint row.
                    if(is_child = 0,
                       isNotNull(span_target) AND call_child = 0
                           AND NOT if(isNull(span_service), isNotNull(child_service_min),
                                      child_without_service = 1
                                          OR ifNull(child_service_min != span_service OR child_service_max != span_service, 0)),
                       renamable))
                GROUP BY has_source, row_source, row_target, row_kind, rename_key
                HAVING call_requests > 0
            )
            ARRAY JOIN [0, 1] AS is_edge
            WHERE is_edge = 0 OR has_source
            GROUP BY is_edge, edge_source, call_target, call_kind
            ORDER BY is_edge, requests DESC, call_kind, call_target NULLS FIRST, edge_source NULLS FIRST
            LIMIT {{query.Limit + 1}} BY is_edge
            """;

        // The window's sort spills once one of its streams holds more than its share of ServiceMapSpillBytes (the limit is
        // divided across them). From ClickHouse 24.12 a sort also waits until the query uses a share of the memory free when
        // it starts (max_bytes_ratio_before_external_sort: 0 in 24.12, half from 25.1), which on a large server can come
        // after max_memory_usage: 0 (SortRatioSetting) turns that wait off, so the byte limit alone decides, as before 24.12. It
        // applies to the query's every sort, the outer ORDER BY's too, which sorts few rows. A server that rejects it
        // (SortRatioRetryAfter) runs the map without it. (An aggregation spills at the lower of its byte limit and that
        // ratio's, so it needs no such setting.)
        var settings = new Dictionary<string, object>
        {
            ["max_bytes_before_external_group_by"] = ServiceMapSpillBytes,
            ["max_bytes_before_external_sort"] = ServiceMapSpillBytes,
            // Its pipelines run in milliseconds: compiling their expressions, aggregates or sorts never pays off (it took
            // up to 50 ms on CI, with compile_expressions alone off). With all three off, the map queries took about
            // 110–180 ms on CI, the pipeline 0–6 ms of it: the rest is parsing, analysis and planning (the conformance
            // tests report it).
            ["compile_expressions"] = 0,
            ["compile_aggregate_expressions"] = 0,
            ["compile_sort_description"] = 0,
        };
        AddTwoLevelAggregation(settings);
        if (SendsSortRatio())
        {
            try
            {
                return await ReadAsync(sql, parameters, Read, cancellationToken,
                    settings: new Dictionary<string, object>(settings) { [SortRatioSetting] = 0 });
            }
            catch (ClickHouseServerException e) when (RejectsSortRatio(e))
            {
                // Without it the sort spills only once the query also uses that share of the memory free when it starts
                // (or, before 24.12, at its byte limit alone). The rejected query sent no rows.
                Interlocked.Exchange(ref _sortRatioRejectedAt, Time.GetTimestamp());
            }

            // Not run again once cancelled (nor a kill sent for a query that never started).
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await ReadAsync(sql, parameters, Read, cancellationToken, settings: settings);

        async Task<ServiceMap> Read(DbDataReader reader)
        {
            var nodes = new List<ServiceMapNode>();
            var edges = new List<ServiceMapEdge>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var latency = (double[])reader.GetValue(6);
                var stats = new ServiceMapStats(
                    Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture),
                    latency[0], latency[1], latency[2]);
                var (target, kind) = (NullableString(reader, 2), reader.GetString(3));
                if (Convert.ToBoolean(reader.GetValue(0), CultureInfo.InvariantCulture))
                {
                    edges.Add(new ServiceMapEdge(NullableString(reader, 1), target, kind, stats));
                }
                else
                {
                    nodes.Add(new ServiceMapNode(target, kind, stats));
                }
            }

            return ServiceMap.Create(nodes, edges, query.Limit);
        }
    }
}
