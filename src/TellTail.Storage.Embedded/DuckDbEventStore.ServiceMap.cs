using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// The service map: one pass over the spans of the lookup window, no join (see GetServiceMapAsync).
public sealed partial class DuckDbEventStore
{
    // The kinds of span that make a call, and that answer one.
    private const string Calling = $"'{SpanKinds.Client}', '{SpanKinds.Producer}'";
    private const string Receiving = $"'{SpanKinds.Server}', '{SpanKinds.Consumer}'";

    /// <inheritdoc />
    /// <remarks>
    /// Hot spans plus the span segments that overlap the lookup window, each span once (the first copy, as
    /// <see cref="GetTraceAsync(string, int, CancellationToken)"/>). Instead of joining spans to their parents, each span is read twice, keyed by its own
    /// id and by its parent's, and a window over (trace, key) gives a child its parent's service and kind, and a span what
    /// its children are: one sort, which DuckDB spills to disk, however many spans the window holds. A call named only by
    /// its address takes the <c>peer.service</c> of the client or producer span around it, and a call without a service
    /// that span's service, which only the call's row under its parent's key sees (the call itself is decided under its
    /// own key): the hash aggregation that gathers the calls by edge keeps each such call apart with that row, by its
    /// span, rather than a second sort. (Splitting those calls off with a UNION ALL would materialize every call row, all
    /// its columns, for the two branches to read: wider than the (duration, failed) pairs gathered here.)
    /// </remarks>
    public Task<ServiceMap> GetServiceMapAsync(ServiceMapQuery query, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => GetServiceMapOnceAsync(query, cancellationToken), cancellationToken);

    private async Task<ServiceMap> GetServiceMapOnceAsync(ServiceMapQuery query, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var (windowFrom, windowTo) = query.LookupWindow;
        var segments = await FetchAsync(await ListSegmentsToSearchAsync(
            connection, new EventSearch { From = windowFrom, To = windowTo }, cancellationToken, SpanSignal.Catalog), cancellationToken);
        // Only the columns read, unless a scope is to be applied: it may read any (resource, ...), and segments of older
        // formats store some of them otherwise (SegmentRows reads each as the current one).
        const string Columns = "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, attributes, service, ingested_at";
        var scope = query.Scope is null ? null : SqlTranslator.Translate(query.Scope, DuckDbDialect.Instance, "scope", TqlTarget.Spans);
        var source = (segments.Count, scope) switch
        {
            (0, null) => $"SELECT {Columns} FROM spans",
            (_, null) => $"SELECT {Columns} FROM spans UNION ALL SELECT {Columns} FROM read_parquet([{string.Join(", ", segments.Select(f => Literal(FullPath(f.Path))))}])",
            (0, _) => $"SELECT {SpanColumns} FROM spans",
            _ => $"SELECT {SpanColumns} FROM spans UNION ALL SELECT {SpanColumns} FROM {SegmentRows(SpanSignal, segments.Select(f => (f.Path, f.Format)))}",
        };

        await using var command = connection.CreateCommand();
        foreach (var parameter in scope?.Parameters ?? [])
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        var dialect = DuckDbDialect.Instance;
        string Attribute(string name)
        {
            var parameter = "attr_" + command.Parameters.Count;
            command.Parameters.Add(new DuckDBParameter(parameter, dialect.JsonMember(name)));
            return $"nullif({dialect.JsonMemberString("attributes", dialect.Parameter(parameter, SqlType.String))}, '')";
        }

        // Of a client or producer span: what it calls when nothing it calls sends spans (ServiceMapQuery).
        string Outgoing(params string[] names) =>
            $"CASE WHEN kind IN ({Calling}) THEN coalesce({string.Join(", ", names.Select(Attribute))}) END";

        command.CommandText =
            $"""
            WITH firsts AS (
                -- A span that names itself as its parent has none.
                SELECT trace_id, span_id, nullif(parent_span_id, span_id) AS parent_id, kind, service, duration_ns, status,
                       start >= $from AND start < $to AS in_range,
                       {Outgoing("peer.service")} AS peer,
                       {Outgoing("db.system.name", "db.system")} AS db,
                       {Outgoing("messaging.system")} AS messaging,
                       {Outgoing("server.address", "net.peer.name")} AS address
                FROM ({source})
                -- The caller's scope, before the copies are told apart: a span outside it is no one's parent or child.
                WHERE start >= $window_from AND start < $window_to{(scope is null ? "" : $" AND ({scope.Sql})")}
                QUALIFY row_number() OVER (PARTITION BY trace_id, span_id ORDER BY {FirstCopyOrder}) = 1
            ),
            -- What a client or producer span calls (target, of target_kind), and whether a span around it may rename the
            -- call (renamable: one with a parent, named only by its address or without a service).
            copies AS (
                SELECT trace_id, span_id, parent_id, service, duration_ns, status, in_range, peer,
                       coalesce(peer, db, messaging, address) AS target,
                       CASE WHEN peer IS NOT NULL THEN '{ServiceMapNodeKinds.Service}'
                            WHEN db IS NOT NULL THEN '{ServiceMapNodeKinds.Database}'
                            WHEN messaging IS NOT NULL THEN '{ServiceMapNodeKinds.Messaging}'
                            ELSE '{ServiceMapNodeKinds.External}' END AS target_kind,
                       parent_id IS NOT NULL AND target IS NOT NULL
                           AND (target_kind = '{ServiceMapNodeKinds.External}' OR service IS NULL) AS renamable,
                       kind IN ({Calling}) AS calling, kind IN ({Receiving}) AS receiving
                FROM firsts
            ),
            linked AS (
                SELECT *,
                       bool_or(is_child = 0) OVER w AS parent_found,
                       max(CASE WHEN is_child = 0 THEN service END) OVER w AS parent_service,
                       bool_or(is_child = 0 AND calling) OVER w AS parent_calling,
                       max(CASE WHEN is_child = 0 THEN peer END) OVER w AS parent_peer,
                       -- Of a span's children: whether one answers a call (a server or consumer span) or makes one to a
                       -- target it names (a client or producer span naming none hides no call around it); and their least
                       -- and greatest service and whether one answering a call has none, which tell in the same sort
                       -- whether one is in another service (a child without a service answering no call, such as a DNS
                       -- lookup, is in none).
                       bool_or(is_child = 1 AND (receiving OR target IS NOT NULL)) OVER w AS call_child,
                       min(CASE WHEN is_child = 1 THEN service END) OVER w AS child_service_min,
                       max(CASE WHEN is_child = 1 THEN service END) OVER w AS child_service_max,
                       bool_or(is_child = 1 AND service IS NULL AND receiving) OVER w AS child_without_service
                FROM (
                    SELECT c.*, r.is_child, CASE WHEN r.is_child = 1 THEN c.parent_id ELSE c.span_id END AS link_id
                    FROM copies c CROSS JOIN (VALUES (0), (1)) r(is_child)
                    WHERE r.is_child = 0 OR c.parent_id IS NOT NULL
                )
                WINDOW w AS (PARTITION BY trace_id, link_id)
            ),
            -- Part 0: entry spans. Part 1: under a span's own key, a call to something that sends no spans; under its
            -- parent's key (hint), what the span around a renamable call names: the service it calls (peer.service, for
            -- a call named only by its address) and the service it is in (for a call without one).
            calls AS (
                SELECT CASE WHEN k.part = 0 THEN l.is_child = 1 AND l.parent_found ELSE true END AS has_source,
                       CASE WHEN k.part = 0 THEN l.parent_service ELSE l.service END AS source,
                       CASE WHEN k.part = 0 THEN l.service ELSE l.target END AS target,
                       CASE WHEN k.part = 0 THEN '{ServiceMapNodeKinds.Service}' ELSE l.target_kind END AS target_kind,
                       CASE WHEN k.part = 1 AND l.renamable THEN l.trace_id || ':' || l.span_id END AS rename_key,
                       k.part = 1 AND l.is_child = 1 AS hint, l.parent_service,
                       -- A call named only by its address takes the parent's peer.service when it has no service or is
                       -- in the parent's (not one from another service's span around it).
                       CASE WHEN l.target_kind = '{ServiceMapNodeKinds.External}' AND (l.service IS NULL OR l.parent_service = l.service)
                            THEN l.parent_peer END AS parent_peer,
                       l.duration_ns, l.status
                FROM linked l CROSS JOIN (VALUES (0), (1)) k(part)
                WHERE l.in_range AND CASE
                    -- An entry span: a root; or a child whose parent isn't stored, is in another service (a span without a
                    -- service is in none unless it answers a call), or is the client or producer span calling this server
                    -- or consumer span (a call within the service).
                    WHEN k.part = 0 THEN CASE WHEN l.is_child = 1 THEN NOT l.parent_found
                                                                       OR (l.parent_service IS DISTINCT FROM l.service AND (l.service IS NOT NULL OR l.receiving))
                                                                       OR (l.receiving AND l.parent_calling)
                                              ELSE l.parent_id IS NULL END
                    -- A call to something that sends no spans: a client or producer span none of whose children answers a
                    -- call, makes one to a target it names or is in another service (internal children in its own service,
                    -- such as a connection, and calls naming no target leave the call standing). Or its hint row.
                    WHEN l.is_child = 0 THEN l.target IS NOT NULL AND NOT l.call_child
                         AND NOT coalesce(CASE WHEN l.service IS NULL THEN l.child_service_min IS NOT NULL
                                               ELSE l.child_without_service OR l.child_service_min <> l.service OR l.child_service_max <> l.service END,
                                          false)
                    ELSE l.renamable
                END
            ),
            -- Each edge's calls as (duration, failed) pairs; a renamable call apart (rename_key), with its hint row. A hint
            -- whose span is no call is dropped.
            merged AS (
                SELECT has_source,
                       coalesce(source, max(parent_service) FILTER (WHERE hint)) AS call_source,
                       coalesce(max(parent_peer) FILTER (WHERE hint), target) AS call_target,
                       CASE WHEN max(parent_peer) FILTER (WHERE hint) IS NOT NULL THEN '{ServiceMapNodeKinds.Service}' ELSE target_kind END AS call_kind,
                       list(struct_pack(d := duration_ns, e := status = '{SpanStatuses.Error}')) FILTER (WHERE NOT hint) AS spans
                FROM calls
                GROUP BY has_source, source, target, target_kind, rename_key
                HAVING count(*) FILTER (WHERE NOT hint) > 0
            ),
            merged_calls AS (
                SELECT has_source, call_source AS source, call_target AS target, call_kind AS target_kind, unnest(spans) AS span
                FROM merged
            )
            SELECT g.is_edge, CASE WHEN g.is_edge THEN c.source END AS edge_source, c.target, c.target_kind,
                   count(*) AS requests,
                   count(*) FILTER (WHERE c.span.e) AS errors,
                   quantile_cont(CAST(c.span.d AS DOUBLE), [0.5, 0.95, 0.99]) AS latency
            FROM merged_calls c CROSS JOIN (VALUES (false), (true)) g(is_edge)
            WHERE NOT g.is_edge OR c.has_source
            GROUP BY g.is_edge, edge_source, c.target, c.target_kind
            QUALIFY row_number() OVER (PARTITION BY g.is_edge ORDER BY count(*) DESC, c.target_kind, c.target NULLS FIRST, edge_source NULLS FIRST) <= $limit
            ORDER BY g.is_edge, requests DESC, c.target_kind, c.target NULLS FIRST, edge_source NULLS FIRST
            """;
        command.Parameters.Add(new DuckDBParameter("from", query.From));
        command.Parameters.Add(new DuckDBParameter("to", query.To));
        command.Parameters.Add(new DuckDBParameter("window_from", windowFrom));
        command.Parameters.Add(new DuckDBParameter("window_to", windowTo));
        command.Parameters.Add(new DuckDBParameter("limit", query.Limit + 1));

        var nodes = new List<ServiceMapNode>();
        var edges = new List<ServiceMapEdge>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var latency = reader.GetFieldValue<List<double>>(6);
            var stats = new ServiceMapStats(reader.GetInt64(4), reader.GetInt64(5), latency[0], latency[1], latency[2]);
            var (target, kind) = (GetNullableString(reader, 2), reader.GetString(3));
            if (reader.GetBoolean(0))
            {
                edges.Add(new ServiceMapEdge(GetNullableString(reader, 1), target, kind, stats));
            }
            else
            {
                nodes.Add(new ServiceMapNode(target, kind, stats));
            }
        }

        return ServiceMap.Create(nodes, edges, query.Limit);
    }
}
