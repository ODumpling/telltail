using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Traces;

namespace TellTail.Storage.Embedded;

// Spans: hot table `spans` in hot.duckdb, sealed to `segments/spans` (see DuckDbEventStore.Segments.cs).
public sealed partial class DuckDbEventStore : ISpanStore, ITraceQuery
{
    // Columns in the shared logical spans schema order.
    private const string SpanColumns =
        "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, status_message, " +
        "attributes, events, links, service, environment, resource, ingested_at, api_key_id";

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
            api_key_id     UINTEGER
        );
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
            api_key_id     UINTEGER
        );
        """;

    private const string MoveStagedSpans =
        $"""
        INSERT INTO spans ({SpanColumns})
        SELECT trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, status_message,
               attributes, events, links, service, environment, map(resource_keys, resource_values), ingested_at, api_key_id
        FROM spans_staging;
        DROP TABLE spans_staging;
        """;

    // Span events and links are stored as JSON arrays with camelCase keys.
    private static readonly JsonSerializerOptions SpanJson = new(JsonSerializerDefaults.Web);

    private long _hotSpanRows;

    /// <summary>Approximate number of spans in the hot table (not yet sealed).</summary>
    public long SpanHotRowCount => Interlocked.Read(ref _hotSpanRows);

    private ref long HotRows(Signal signal) => ref signal == SpanSignal ? ref _hotSpanRows : ref _hotRows;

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
    /// (e.g. a client retry after a lost response) is returned once, the first ingested.
    /// </summary>
    public async Task<IReadOnlyList<Span>> GetTraceAsync(
        string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default)
    {
        // Entered before the catalog is read: segment files this query lists aren't deleted until it ends.
        using var lease = _reaper.Enter();
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // One snapshot for catalog + hot: a seal committing in between can't hide or double rows.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var paths = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT path FROM span_segments";
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                paths.Add(Literal(FullPath(reader.GetString(0))));
            }
        }

        var source = $"SELECT {SpanColumns} FROM spans WHERE trace_id = $trace_id";
        if (paths.Count > 0)
        {
            source += $" UNION ALL SELECT {SpanColumns} FROM read_parquet([{string.Join(", ", paths)}]) WHERE trace_id = $trace_id";
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT {SpanColumns} FROM ({source})
            QUALIFY row_number() OVER (PARTITION BY span_id ORDER BY ingested_at) = 1
            ORDER BY start, span_id
            LIMIT $limit
            """;
        command.Parameters.Add(new DuckDBParameter("trace_id", traceId));
        command.Parameters.Add(new DuckDBParameter("limit", limit));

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
            });
        }

        return spans;
    }
}
