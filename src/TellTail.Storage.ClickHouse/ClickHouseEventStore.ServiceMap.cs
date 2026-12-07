using System.Globalization;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

// The service map: one pass over the spans of the lookup window, no join (see GetServiceMapAsync).
public sealed partial class ClickHouseEventStore
{
    // Stored span starts lie in the range a Date holds (ingest refuses others), so the lookup window is clamped to it:
    // its bounds then always prune partitions, and stay in DateTime64's range.
    private static readonly DateTimeOffset StoredFrom = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset StoredTo = new(2149, 6, 7, 0, 0, 0, TimeSpan.Zero);

    // The kinds of span that make a call, and that answer one.
    private const string Calling = $"'{SpanKinds.Client}', '{SpanKinds.Producer}'";
    private const string Receiving = $"'{SpanKinds.Server}', '{SpanKinds.Consumer}'";

    /// <summary>
    /// Past this many bytes, the service map's aggregations and its window's sort spill to disk rather than
    /// hold every span of the window in memory. Settable so tests run the spilling paths on a few spans.
    /// </summary>
    internal long ServiceMapSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <inheritdoc />
    /// <remarks>
    /// Each span once (the first copy, as <see cref="GetTraceAsync"/>: a GROUP BY rather than a sort). Instead of joining
    /// spans to their parents (a hash join holds one side in memory), each span is read twice, keyed by its own id and by
    /// its parent's, and a window over (trace, key) gives a child its parent's service and kind, and a span what its
    /// children are. A call named only by its address takes the <c>peer.service</c> of the client or producer span around
    /// it, which only the call's row under its parent's key sees (the call itself is decided under its own key): the
    /// aggregation that gathers the calls by edge (into quantile states) keeps each such call apart with that row, by its
    /// span, rather than a second sort. The aggregations and the window's sort spill to disk past
    /// <see cref="ServiceMapSpillBytes"/>; the query is killed on cancel.
    /// </remarks>
    public async Task<ServiceMap> GetServiceMapAsync(ServiceMapQuery query, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var range = TimeConditions(query.From, query.To, parameters, "start");
        var (windowFrom, windowTo) = query.LookupWindow;
        parameters.AddParameter("window_from", Microseconds(windowFrom < StoredFrom ? StoredFrom : windowFrom));
        parameters.AddParameter("window_to", Microseconds(windowTo > StoredTo ? StoredTo : windowTo));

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
        // for the window's aggregates and the comparisons on them.
        var sql =
            $$"""
            SELECT is_edge, if(is_edge, call_source, NULL) AS edge_source, call_target, call_kind,
                   sum(call_requests) AS requests,
                   sum(call_errors) AS errors,
                   quantilesExactInclusiveMerge(0.5, 0.95, 0.99)(call_durations) AS latency
            FROM (
                SELECT has_source, call_source,
                       coalesce(rename_peer, row_target) AS call_target,
                       if(isNotNull(rename_peer), '{{ServiceMapNodeKinds.Service}}', row_kind) AS call_kind,
                       call_requests, call_errors, call_durations
                FROM (
                    -- Each edge's calls; a call named only by its address apart, with its part 2 row, which (if any)
                    -- names the service it calls. A part 2 row whose span is no call is dropped.
                    SELECT has_source, call_source, row_target, row_kind,
                           anyIf(parent_peer, is_hint) AS rename_peer,
                           countIf(NOT is_hint) AS call_requests,
                           countIf(NOT is_hint AND call_status = '{{SpanStatuses.Error}}') AS call_errors,
                           quantilesExactInclusiveStateIf(0.5, 0.95, 0.99)(toFloat64(call_duration), NOT is_hint) AS call_durations
                    FROM (
                        -- Part 0: entry spans; part 1: calls to something that sends no spans; part 2: a call's row under its
                        -- parent's key, for one named only by its address inside a span naming a service (peer.service). A
                        -- call named only by its address (that has a parent) is keyed by its span (rename_*), as its part 2
                        -- row is.
                        SELECT if(part = 0, is_child = 1 AND parent_found = 1, true) AS has_source,
                               if(part = 0, parent_service, span_service) AS call_source,
                               if(part = 0, span_service, coalesce(peer, db, messaging, address)) AS row_target,
                               multiIf(part = 0 OR peer IS NOT NULL, '{{ServiceMapNodeKinds.Service}}',
                                       db IS NOT NULL, '{{ServiceMapNodeKinds.Database}}',
                                       messaging IS NOT NULL, '{{ServiceMapNodeKinds.Messaging}}',
                                       '{{ServiceMapNodeKinds.External}}') AS row_kind,
                               part = 2 AS is_hint, parent_peer,
                               if(part > 0 AND parent_id IS NOT NULL AND isNull(coalesce(peer, db, messaging)), trace_id, NULL) AS rename_trace,
                               if(part > 0 AND parent_id IS NOT NULL AND isNull(coalesce(peer, db, messaging)), span_id, NULL) AS rename_span,
                               span_duration AS call_duration, span_status AS call_status
                        FROM (
                            SELECT trace_id, span_id, link_id, is_child, parent_id, span_service, span_kind, span_duration, span_status, in_range,
                                   peer, db, messaging, address,
                                   max(1 - is_child) OVER w AS parent_found,
                                   max(if(is_child = 0, span_service, NULL)) OVER w AS parent_service,
                                   max(if(is_child = 0, span_kind, NULL)) OVER w AS parent_kind,
                                   max(if(is_child = 0, peer, NULL)) OVER w AS parent_peer,
                                   -- Of a span's children: whether one answers a call (a server or consumer span) or makes one to a
                                   -- target it names (a client or producer span naming none hides no call around it); and their least
                                   -- and greatest service and whether one answering a call has none, which tell in the same sort
                                   -- whether one is in another service (a child without a service answering no call, such as a DNS
                                   -- lookup, is in none).
                                   max(if(is_child = 1 AND (span_kind IN ({{Receiving}})
                                                            OR (span_kind IN ({{Calling}}) AND isNotNull(coalesce(peer, db, messaging, address)))),
                                          1, 0)) OVER w AS call_child,
                                   min(if(is_child = 1, span_service, NULL)) OVER w AS child_service_min,
                                   max(if(is_child = 1, span_service, NULL)) OVER w AS child_service_max,
                                   max(if(is_child = 1 AND isNull(span_service) AND span_kind IN ({{Receiving}}), 1, 0)) OVER w AS child_without_service
                            FROM (
                                SELECT trace_id, span_id, tupleElement(copy, 1) AS parent_id, CAST(tupleElement(copy, 2) AS Nullable(String)) AS span_service,
                                       tupleElement(copy, 3) AS span_duration, tupleElement(copy, 4) AS span_status,
                                       tupleElement(copy, 5) AS in_range, tupleElement(copy, 6) AS peer, tupleElement(copy, 7) AS db,
                                       tupleElement(copy, 8) AS messaging, tupleElement(copy, 9) AS address,
                                       CAST(tupleElement(copy, 10) AS String) AS span_kind,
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
                        ARRAY JOIN [0, 1, 2] AS part
                        WHERE in_range AND multiIf(part = 0,
                            -- An entry span: a root; or a child whose parent isn't stored, is in another service (a span
                            -- without a service is in none unless it answers a call), or is the client or producer span
                            -- calling this server or consumer span (a call within the service).
                            if(is_child = 1,
                               parent_found = 0
                                   OR (coalesce(parent_service != span_service, isNull(parent_service) != isNull(span_service))
                                       AND (isNotNull(span_service) OR span_kind IN ({{Receiving}})))
                                   OR (span_kind IN ({{Receiving}}) AND ifNull(parent_kind, '') IN ({{Calling}})),
                               parent_id IS NULL),
                            part = 1,
                            -- A call to something that sends no spans: a client or producer span none of whose children
                            -- answers a call, makes one to a target it names or is in another service (internal children in
                            -- its own service, such as a connection, and calls naming no target leave the call standing).
                            is_child = 0 AND coalesce(peer, db, messaging, address) IS NOT NULL AND call_child = 0
                                AND NOT if(isNull(span_service), isNotNull(child_service_min),
                                           child_without_service = 1
                                               OR ifNull(child_service_min != span_service OR child_service_max != span_service, 0)),
                            is_child = 1 AND parent_peer IS NOT NULL AND isNull(coalesce(peer, db, messaging)) AND address IS NOT NULL)
                    )
                    GROUP BY has_source, call_source, row_target, row_kind, rename_trace, rename_span
                    HAVING call_requests > 0
                )
            )
            ARRAY JOIN [0, 1] AS is_edge
            WHERE is_edge = 0 OR has_source
            GROUP BY is_edge, edge_source, call_target, call_kind
            ORDER BY is_edge, requests DESC, call_kind, call_target NULLS FIRST, edge_source NULLS FIRST
            LIMIT {{query.Limit + 1}} BY is_edge
            """;

        var settings = new Dictionary<string, object>
        {
            ["max_bytes_before_external_group_by"] = ServiceMapSpillBytes,
            ["max_bytes_before_external_sort"] = ServiceMapSpillBytes,
            // Its pipelines run in milliseconds: compiling their expressions never pays off, and took up to 46 ms on CI.
            ["compile_expressions"] = 0,
        };
        return await ReadAsync(sql, parameters, async reader =>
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
        }, cancellationToken, settings: settings);
    }
}
