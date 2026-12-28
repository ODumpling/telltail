using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Spans: hot table `spans` in hot.duckdb, sealed to `segments/spans` (see DuckDbEventStore.Segments.cs).
public sealed partial class DuckDbEventStore : ISpanStore, ITraceQuery
{
    // Columns in the shared logical spans schema order.
    private const string SpanColumns =
        "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, status_message, " +
        "attributes, events, links, service, environment, resource, ingested_at, api_key_id, error_group";

    // Which copy of a span stored more than once counts (the waterfall and the trace list agree, and the list's filter
    // tests it, but for copies equal in all of these): the first ingested; the rest only breaks ties, and copies equal in
    // all of these summarize the same, though a filter may find one the waterfall (CopyTieBreak) doesn't show.
    private const string FirstCopyOrder =
        "ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST";

    // The waterfall's last tie-break, between copies equal in all of FirstCopyOrder (#320): the columns it leaves out, so
    // the copy shown doesn't depend on how the sort runs. A map by its keys, then its values (each in the order stored).
    // As the ClickHouse store's. The trace list leaves it out: it summarizes only FirstCopyOrder's columns, which such
    // copies share.
    private const string CopyTieBreak =
        "kind, status_message NULLS LAST, environment NULLS LAST, api_key_id NULLS LAST, error_group NULLS LAST, " +
        "attributes, events, links, map_keys(resource), map_values(resource)";

    private const string SpanSchema =
        """
        CREATE TABLE IF NOT EXISTS spans (
            trace_id       VARCHAR NOT NULL,
            span_id        VARCHAR NOT NULL,
            parent_span_id VARCHAR,
            name           VARCHAR NOT NULL,
            kind           VARCHAR NOT NULL,
            start          TIMESTAMPTZ NOT NULL,
            duration_ns    BIGINT NOT NULL,
            status         VARCHAR NOT NULL,
            status_message VARCHAR,
            attributes     JSON NOT NULL,
            events         JSON NOT NULL,
            links          JSON NOT NULL,
            service        VARCHAR,
            environment    VARCHAR,
            resource       MAP(VARCHAR, VARCHAR) NOT NULL,
            ingested_at    TIMESTAMPTZ NOT NULL,
            api_key_id     UINTEGER,
            error_group    VARCHAR
        );
        ALTER TABLE spans ADD COLUMN IF NOT EXISTS error_group VARCHAR;
        """;

    // Same staging trick as events: the appender can't write MAP values.
    private const string SpanStagingSchema =
        """
        CREATE TEMP TABLE IF NOT EXISTS spans_staging (
            trace_id       VARCHAR,
            span_id        VARCHAR,
            parent_span_id VARCHAR,
            name           VARCHAR,
            kind           VARCHAR,
            start          TIMESTAMPTZ,
            duration_ns    BIGINT,
            status         VARCHAR,
            status_message VARCHAR,
            attributes     VARCHAR,
            events         VARCHAR,
            links          VARCHAR,
            service        VARCHAR,
            environment    VARCHAR,
            resource_keys  VARCHAR[],
            resource_values VARCHAR[],
            ingested_at    TIMESTAMPTZ,
            api_key_id     UINTEGER,
            error_group    VARCHAR
        );
        """;

    private const string MoveStagedSpans =
        $"""
        INSERT INTO spans ({SpanColumns})
        SELECT trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, status_message,
               attributes, events, links, service, environment, map(resource_keys, resource_values), ingested_at, api_key_id, error_group
        FROM spans_staging;
        DROP TABLE spans_staging;
        """;

    // Span events and links are stored as JSON arrays with camelCase keys.
    private static readonly JsonSerializerOptions SpanJson = new(JsonSerializerDefaults.Web);

    private long _hotSpanRows;

    /// <summary>Approximate number of spans in the hot table (not yet sealed).</summary>
    public long SpanHotRowCount => Interlocked.Read(ref _hotSpanRows);

    private ref long HotRows(Signal signal) =>
        ref signal == SpanSignal ? ref _hotSpanRows
        : ref signal == MetricSignal ? ref _hotMetricRows
        : ref signal == ProfileSignal ? ref _hotProfileRows
        : ref _hotRows;

    public async Task AppendAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default)
    {
        if (spans.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, SpanStagingSchema, cancellationToken);

        using (var appender = connection.CreateAppender("spans_staging"))
        {
            foreach (var s in spans)
            {
                cancellationToken.ThrowIfCancellationRequested();
                appender.CreateRow()
                    .AppendValue(s.TraceId)
                    .AppendValue(s.SpanId)
                    .AppendValue(s.ParentSpanId)
                    .AppendValue(s.Name)
                    .AppendValue(s.Kind)
                    .AppendValue(s.Start)
                    .AppendValue(s.DurationNs)
                    .AppendValue(s.Status)
                    .AppendValue(s.StatusMessage)
                    .AppendValue(JsonSerializer.Serialize(s.Attributes))
                    .AppendValue(JsonSerializer.Serialize(s.Events, SpanJson))
                    .AppendValue(JsonSerializer.Serialize(s.Links, SpanJson))
                    .AppendValue(s.Service)
                    .AppendValue(s.Environment)
                    .AppendValue(s.Resource.Keys.ToList())
                    .AppendValue(s.Resource.Values.ToList())
                    .AppendValue(s.IngestedAt)
                    .AppendValue(s.ApiKeyId)
                    .AppendValue(s.ErrorGroup)
                    .EndRow();
            }
        }

        await ExecuteAsync(connection, MoveStagedSpans, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Add(ref _hotSpanRows, spans.Count);
    }

    /// <summary>
    /// Hot spans plus every cataloged span segment, filtered by trace id. Segments are sorted by trace id, so
    /// Parquet row-group statistics skip all but the row group that can hold the trace. A span stored twice
    /// (e.g. a client retry after a lost response) is returned once, the first ingested (<see cref="FirstCopyOrder"/>;
    /// copies equal in all of it, by <see cref="CopyTieBreak"/>).
    /// </summary>
    public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default) =>
        GetTraceAsync(traceId, limit, null, cancellationToken);

    /// <inheritdoc cref="GetTraceAsync(string, int, CancellationToken)"/>
    /// <remarks>The filter tests the copy of each span that is returned, after the copies are told apart.</remarks>
    public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit, Predicate? filter, CancellationToken cancellationToken) =>
        RetryScanRaceAsync(() => GetTraceOnceAsync(traceId, limit, filter, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<Span>> GetTraceOnceAsync(string traceId, int limit, Predicate? filter, CancellationToken cancellationToken)
    {
        // Entered before the catalog is read: segment files this query lists aren't deleted until it ends.
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // One snapshot for catalog + hot: a seal committing in between can't hide or double rows.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var files = new List<(string Path, int Format)>();
        await using (var list = connection.CreateCommand())
        {
            // Archived segments whose trace id sidecar rules the trace out aren't downloaded.
            // A query that reads no archived segment lists only local ones (QueryLease.SkipsArchived).
            list.CommandText = "SELECT path, format, CASE WHEN archive_key IS NOT NULL THEN bloom END FROM span_segments"
                + (lease.SkipsArchived ? " WHERE archive_key IS NULL" : "");
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (GetNullableString(reader, 2) is { } sidecar && LoadBloom(sidecar) is { } bloom && !bloom.MayContainKey(traceId))
                {
                    continue;
                }

                files.Add((reader.GetString(0), reader.IsDBNull(1) ? 0 : reader.GetInt32(1)));
            }
        }

        var paths = await ReadPathsAsync([.. files.Select(f => f.Path)], cancellationToken);
        files = [.. files.Select((f, i) => (paths[i], f.Format))];
        var source = $"SELECT {SpanColumns} FROM spans WHERE trace_id = $trace_id";
        if (files.Count > 0)
        {
            source += $" UNION ALL SELECT {SpanColumns} FROM {SegmentRows(SpanSignal, files)} WHERE trace_id = $trace_id";
        }

        // Spans stored once are read as they are; only the copies are sorted, by FirstCopyOrder and CopyTieBreak (#320).
        // Sorting every span by both took three times as long as reading the trace twice, as here (a million spans of a
        // trace, in Parquet: 1.8 to 2.6 s against 0.3 to 0.4 s; 1.0 to 1.6 s sorting by FirstCopyOrder alone).
        var scope = filter is null ? null : SqlTranslator.Translate(filter, DuckDbDialect.Instance, "scope", TqlTarget.Spans);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT {SpanColumns} FROM (
                SELECT {SpanColumns} FROM ({source}) QUALIFY count(*) OVER (PARTITION BY span_id) = 1
                UNION ALL
                SELECT {SpanColumns} FROM (SELECT {SpanColumns} FROM ({source}) QUALIFY count(*) OVER (PARTITION BY span_id) > 1)
                QUALIFY row_number() OVER (PARTITION BY span_id ORDER BY {FirstCopyOrder}, {CopyTieBreak}) = 1)
            {(scope is null ? "" : "WHERE " + scope.Sql)}
            ORDER BY start, span_id
            LIMIT $limit
            """;
        command.Parameters.Add(new DuckDBParameter("trace_id", traceId));
        command.Parameters.Add(new DuckDBParameter("limit", limit));
        foreach (var parameter in scope?.Parameters ?? [])
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        var spans = new List<Span>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            spans.Add(new Span
            {
                TraceId = rows.GetString(0),
                SpanId = rows.GetString(1),
                ParentSpanId = GetNullableString(rows, 2),
                Name = rows.GetString(3),
                Kind = rows.GetString(4),
                Start = rows.GetFieldValue<DateTimeOffset>(5),
                DurationNs = rows.GetInt64(6),
                Status = rows.GetString(7),
                StatusMessage = GetNullableString(rows, 8),
                Attributes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rows.GetString(9))!,
                Events = JsonSerializer.Deserialize<List<SpanEvent>>(rows.GetString(10), SpanJson)!,
                Links = JsonSerializer.Deserialize<List<SpanLink>>(rows.GetString(11), SpanJson)!,
                Service = GetNullableString(rows, 12),
                Environment = GetNullableString(rows, 13),
                Resource = rows.GetFieldValue<Dictionary<string, string>>(14),
                IngestedAt = rows.GetFieldValue<DateTimeOffset>(15),
                ApiKeyId = rows.IsDBNull(16) ? null : rows.GetFieldValue<uint>(16),
                ErrorGroup = GetNullableString(rows, 17),
            });
        }

        return spans;
    }

    /// <inheritdoc />
    /// <remarks>
    /// First the ids of traces with a matching span in range (hot spans plus the span segments that overlap the range),
    /// then those traces' spans from hot and every span segment (row-group stats prune by trace id), so a trace that
    /// straddles the range or a seal is summarized whole, like <see cref="GetTraceAsync(string, int, CancellationToken)"/>. A span stored twice counts once,
    /// as the copy <see cref="GetTraceAsync(string, int, CancellationToken)"/> returns, for the summary as well as for the filter and range (of copies
    /// alike in all of <see cref="FirstCopyOrder"/>, any one: they summarize the same, but the filter may test another
    /// than the waterfall shows).
    /// </remarks>
    public Task<IReadOnlyList<TraceSummary>> ListTracesAsync(TraceSearch search, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListTracesOnceAsync(search, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<TraceSummary>> ListTracesOnceAsync(TraceSearch search, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var segments = await ListSegmentsToSearchAsync(
            connection, new EventSearch { From = search.From, To = search.To }, cancellationToken, SpanSignal.Catalog);
        var allSegments = search.From is null && search.To is null
            ? segments
            : await ListSegmentsToSearchAsync(connection, new EventSearch(), cancellationToken, SpanSignal.Catalog);
        string Source(string columns, List<SegmentFile> files) => files.Count == 0
            ? $"SELECT {columns} FROM spans"
            : $"SELECT {columns} FROM spans UNION ALL SELECT {columns} FROM {SegmentRows(SpanSignal, files.Select(f => (f.Path, f.Format)))}";

        var conditions = new List<string>(3);
        if (search.From is not null)
        {
            conditions.Add("start >= $from");
        }

        if (search.To is not null)
        {
            conditions.Add("start < $to");
        }

        var tql = search.Filter is null ? null : SqlTranslator.Translate(search.Filter, DuckDbDialect.Instance, target: TqlTarget.Spans, now: search.Now ?? DateTimeOffset.UtcNow);
        if (tql is not null)
        {
            conditions.Add(tql.Sql);
        }

        // The caller's scope: only spans within it are matched (candidates), summarized or the root (in_scope, below).
        var scope = search.Scope is null ? null : SqlTranslator.Translate(search.Scope, DuckDbDialect.Instance, "scope", TqlTarget.Spans, now: search.Now ?? DateTimeOffset.UtcNow);
        var parameters = (tql?.Parameters ?? []).Concat(scope?.Parameters ?? []).ToList();

        var order = search.Sort == TraceSort.Duration ? "duration_ns DESC, trace_id" : "start DESC, trace_id DESC";
        var candidateConditions = scope is null ? conditions : [.. conditions, scope.Sql];
        var where = candidateConditions.Count == 0 ? "" : "WHERE " + string.Join(" AND ", candidateConditions);
        var inRange = segments.Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
        segments = await FetchAsync(segments, cancellationToken);

        // The candidate trace ids, when read up front (below); else the query finds them itself.
        List<string>? traceIds = null;
        if (allSegments.Count != inRange.Count)
        {
            // Segments outside the range only hold spans of the traces matching in it: archived ones whose trace id
            // sidecar rules all of those out aren't downloaded.
            var outside = allSegments.Where(s => !inRange.Contains(s.Path)).ToList();
            var sidecars = await ArchivedSidecarsAsync(connection, SpanSignal, cancellationToken);
            if (outside.Any(s => sidecars.ContainsKey(s.Path)))
            {
                traceIds = [];
                await using (var candidates = connection.CreateCommand())
                {
                    candidates.CommandText = $"SELECT DISTINCT trace_id FROM ({Source(SpanColumns, segments)}) {where}";
                    AddTimeParameters(candidates, search.From, search.To);
                    foreach (var parameter in parameters)
                    {
                        candidates.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
                    }

                    await using var ids = await candidates.ExecuteReaderAsync(cancellationToken);
                    while (await ids.ReadAsync(cancellationToken))
                    {
                        traceIds.Add(ids.GetString(0));
                    }
                }

                // Hashed once, not once per sidecar; each sidecar stops at the first id it may hold.
                var hashes = traceIds.Select(TokenBloom.KeyHash).ToArray();
                outside = [.. outside.Where(s =>
                    !sidecars.TryGetValue(s.Path, out var sidecar) || LoadBloom(sidecar) is not { } bloom || hashes.Any(bloom.MayContainKeyHash))];
            }

            allSegments = [.. segments, .. await FetchAsync(outside, cancellationToken)];
        }
        else
        {
            allSegments = segments;
        }

        await using var command = connection.CreateCommand();
        // Candidates: traces with a matching span in range (any copy). Then their spans, each once (first by
        // FirstCopyOrder: the copy the waterfall shows, but of copies tied on it, any one, which summarizes the same but
        // may differ in what the filter tests, such as attributes), and the traces where one of those still matches. The
        // root is the parentless span, else the earliest; of those that start together, the lowest span id (each span is
        // there once, #320): arg_min over (has parent, start, span id), as ClickHouse's. One struct so a root without a
        // service doesn't take a child's (arg_min skips null args). Durations are summed in 128 bits: nanoseconds after
        // 2262 overflow 64.
        command.CommandText =
            $"""
            WITH candidates AS (
                {(traceIds is null ? $"SELECT DISTINCT trace_id FROM ({Source(SpanColumns, segments)}) {where}" : "SELECT unnest($candidates) AS trace_id")}
            )
            SELECT trace_id, start, duration_ns, root.name, root.service, spans, errors, has_root FROM (
                SELECT trace_id,
                       min(start) AS start,
                       CAST(least(max(CAST(epoch_us(start) AS HUGEINT) * 1000 + duration_ns) - min(CAST(epoch_us(start) AS HUGEINT)) * 1000,
                                  9223372036854775807) AS BIGINT) AS duration_ns,
                       arg_min(struct_pack(name := name, service := service), (parent_span_id IS NOT NULL, start, span_id)) AS root,
                       count(*) AS spans,
                       count(*) FILTER (WHERE status = 'Error') AS errors,
                       bool_or(parent_span_id IS NULL) AS has_root
                FROM (
                    SELECT trace_id, span_id, parent_span_id, name, service, start, duration_ns, status,
                           {(conditions.Count == 0 ? "true" : $"({string.Join(" AND ", conditions)})")} AS is_match,
                           {scope?.Sql ?? "true"} AS in_scope
                    FROM ({Source(SpanColumns, allSegments)})
                    WHERE trace_id IN (SELECT trace_id FROM candidates)
                    QUALIFY row_number() OVER (PARTITION BY trace_id, span_id ORDER BY {FirstCopyOrder}) = 1
                )
                WHERE in_scope
                GROUP BY trace_id
                HAVING bool_or(is_match)
            )
            ORDER BY {order}
            LIMIT $limit
            """;
        command.Parameters.Add(new DuckDBParameter("limit", search.Limit));
        if (traceIds is not null)
        {
            command.Parameters.Add(new DuckDBParameter("candidates", traceIds));
        }

        AddTimeParameters(command, search.From, search.To);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        var traces = new List<TraceSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            traces.Add(new TraceSummary(
                reader.GetString(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetInt64(2),
                reader.GetString(3),
                GetNullableString(reader, 4),
                (int)reader.GetInt64(5),
                (int)reader.GetInt64(6),
                reader.GetBoolean(7)));
        }

        return traces;
    }
}
