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

    // Past these, the deduplicating aggregation and the window's sort spill to disk rather than hold every span of the
    // window in memory.
    private const long SpillBytes = 512L * 1024 * 1024;

    private static Dictionary<string, object> SpillSettings() => new()
    {
        ["max_bytes_before_external_group_by"] = SpillBytes,
        ["max_bytes_before_external_sort"] = SpillBytes,
    };

    /// <inheritdoc />
    /// <remarks>
    /// Each span once (the first copy, as <see cref="GetTraceAsync"/>: a GROUP BY rather than a sort). Instead of joining
    /// spans to their parents (a hash join holds one side in memory), each span is read twice, keyed by its own id and by
    /// its parent's, and a window over (trace, key) gives a child its parent's service and a span whether it has a child.
    /// The aggregation and the window's sort spill to disk past <see cref="SpillBytes"/>; the query is killed on cancel.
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
            parameters.AddParameter(parameter, dialect.JsonPath([name]));
            return $"nullIf({dialect.JsonValue("attributes", dialect.Parameter(parameter, SqlType.String), SqlType.String)}, '')";
        }

        // Of a client or producer span: what it calls when nothing it calls sends spans (ServiceMapQuery).
        string Outgoing(params string[] names) =>
            $"if(kind IN ('{SpanKinds.Client}', '{SpanKinds.Producer}'), coalesce({string.Join(", ", names.Select(Attribute))}), NULL)";

        // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query.
        // LIMIT BY takes its length as written (a number computed here, never request text).
        // copy: the first copy's (parent, service, duration, status, in range, peer, db, messaging, address).
        var sql =
            $$"""
            SELECT is_edge, if(is_edge, call_source, NULL) AS edge_source, call_target, call_kind,
                   count() AS requests,
                   countIf(call_status = '{{SpanStatuses.Error}}') AS errors,
                   quantilesExactInclusive(0.5, 0.95, 0.99)(toFloat64(call_duration)) AS latency
            FROM (
                SELECT if(part = 0, is_child = 1 AND parent_found = 1, true) AS has_source,
                       if(part = 0, parent_service, span_service) AS call_source,
                       if(part = 0, span_service, coalesce(peer, db, messaging, address)) AS call_target,
                       multiIf(part = 0 OR peer IS NOT NULL, '{{ServiceMapNodeKinds.Service}}',
                               db IS NOT NULL, '{{ServiceMapNodeKinds.Database}}',
                               messaging IS NOT NULL, '{{ServiceMapNodeKinds.Messaging}}',
                               '{{ServiceMapNodeKinds.External}}') AS call_kind,
                       span_duration AS call_duration, span_status AS call_status
                FROM (
                    SELECT trace_id, link_id, is_child, parent_id, span_service, span_duration, span_status, in_range,
                           peer, db, messaging, address,
                           max(1 - is_child) OVER w AS parent_found,
                           max(if(is_child = 0, span_service, NULL)) OVER w AS parent_service,
                           max(is_child) OVER w AS has_child
                    FROM (
                        SELECT trace_id, tupleElement(copy, 1) AS parent_id, tupleElement(copy, 2) AS span_service,
                               tupleElement(copy, 3) AS span_duration, tupleElement(copy, 4) AS span_status,
                               tupleElement(copy, 5) AS in_range, tupleElement(copy, 6) AS peer, tupleElement(copy, 7) AS db,
                               tupleElement(copy, 8) AS messaging, tupleElement(copy, 9) AS address,
                               is_child, if(is_child = 1, parent_id, span_id) AS link_id
                        FROM (
                            SELECT trace_id, span_id,
                                   argMin(
                                       tuple(parent_span_id, service, duration_ns, status, {{(range.Count == 0 ? "true" : string.Join(" AND ", range))}},
                                             {{Outgoing("peer.service")}},
                                             {{Outgoing("db.system.name", "db.system")}},
                                             {{Outgoing("messaging.system")}},
                                             {{Outgoing("server.address", "net.peer.name")}}),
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
                    -- An entry span: a root, or a child whose parent isn't stored or is in another service.
                    if(is_child = 1,
                       parent_found = 0 OR coalesce(parent_service != span_service, isNull(parent_service) != isNull(span_service)),
                       parent_id IS NULL),
                    -- A call to something that sends no spans: a client or producer span without a child.
                    is_child = 0 AND has_child = 0 AND coalesce(peer, db, messaging, address) IS NOT NULL)
            )
            ARRAY JOIN [0, 1] AS is_edge
            WHERE is_edge = 0 OR has_source
            GROUP BY is_edge, edge_source, call_target, call_kind
            ORDER BY is_edge, requests DESC, call_kind, call_target NULLS FIRST, edge_source NULLS FIRST
            LIMIT {{query.Limit + 1}} BY is_edge
            """;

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
        }, cancellationToken, settings: SpillSettings());
    }
}
