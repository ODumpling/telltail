using System.Globalization;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

// Spans: the `spans` table (daily partitions, bloom filter on trace_id; see ClickHouseSchema).
public sealed partial class ClickHouseEventStore : ISpanStore, ITraceQuery
{
    private const string SpanColumns =
        "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, status_message, " +
        "attributes, events, links, service, environment, resource, ingested_at, api_key_id, error_group";

    private static readonly string[] SpanColumnNames = SpanColumns.Split(", ");

    // Span events and links are stored as JSON arrays with camelCase keys, like the embedded store.
    private static readonly JsonSerializerOptions SpanJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Past this many bytes, a trace search's sort (every span of its candidate traces, to keep each span's first copy)
    /// and its aggregation by trace, and the waterfall's sort of a trace's spans, spill to disk rather than hold those
    /// spans in memory (a sort's limit is shared across its streams, and it spills whatever the server's free memory).
    /// Settable so tests run the spilling paths on a few spans.
    /// </summary>
    internal long TraceSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// From this many characters of filter SQL, a trace search runs with ClickHouse's old analyzer
    /// (<c>allow_experimental_analyzer = 0</c>). Trace search writes its filter twice, and at the length limit the new
    /// analyzer spent longer analysing the SQL of some filters than the query timeout: on CI's ClickHouse 25.8,
    /// <c>a = b or a = b or ...</c> (1.2 MB of SQL per copy) about 23 s and <c>a % a % ... = b</c> chains (1.8 MB)
    /// about 74 s, which the old one ran in 5 and 10 s (#210). Ordinary filters, a few KiB of SQL, keep the new one:
    /// there it costs nothing, and the old one raised the peak memory of a search over 1.2 million spans that doesn't
    /// spill (361 to 436 MiB). About 80 attribute reads come to this size; every filter shape at the length limit the
    /// tests run is at least 130 KiB. The translator's SQL keeps to what the old analyzer binds right (lambda names are
    /// never reused in a statement).
    /// </summary>
    internal const int OldAnalyzerFilterSql = 64 * 1024;

    public async Task AppendAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default)
    {
        if (spans.Count == 0)
        {
            return;
        }

        var rows = spans.Select(s => new object?[]
        {
            s.TraceId,
            s.SpanId,
            s.ParentSpanId,
            s.Name,
            s.Kind,
            Microseconds(s.Start),
            s.DurationNs,
            s.Status,
            s.StatusMessage,
            AttributesJson(s.Attributes),
            JsonSerializer.Serialize(s.Events, SpanJson),
            JsonSerializer.Serialize(s.Links, SpanJson),
            s.Service,
            s.Environment,
            new Dictionary<string, string>(s.Resource),
            Microseconds(s.IngestedAt),
            s.ApiKeyId,
            s.ErrorGroup,
        });

        await _client.InsertBinaryAsync("spans", SpanColumnNames, rows!, InsertOptionsFor(spans.Count), cancellationToken);
    }

    /// <summary>
    /// The trace's spans through the trace id bloom filter. A span stored twice (e.g. a client retry after a lost
    /// response) is returned once, the first ingested.
    /// </summary>
    public async Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("trace_id", traceId);
        parameters.AddParameter("limit", limit);
        var sql =
            $$"""
            SELECT {{SpanColumns}} FROM (
                SELECT {{SpanColumns}} FROM spans WHERE trace_id = {trace_id:String}
                ORDER BY span_id, {{FirstCopyOrder}} LIMIT 1 BY span_id
            )
            ORDER BY start, span_id
            LIMIT {limit:UInt32}
            """;

        // A trace sent without end (a runaway loop) can have millions of spans, each with its attributes: the sort that keeps
        // the first copies spills past TraceSpillBytes, whatever the server's free memory (ReadSpillingSortAsync).
        var settings = new Dictionary<string, object> { ["max_bytes_before_external_sort"] = TraceSpillBytes };
        return await ReadSpillingSortAsync(sql, parameters, async reader =>
        {
            var spans = new List<Span>();
            while (await reader.ReadAsync(cancellationToken))
            {
                spans.Add(new Span
                {
                    TraceId = reader.GetString(0),
                    SpanId = reader.GetString(1),
                    ParentSpanId = NullableString(reader, 2),
                    Name = reader.GetString(3),
                    Kind = reader.GetString(4),
                    Start = Utc(reader.GetValue(5)),
                    DurationNs = Convert.ToInt64(reader.GetValue(6), CultureInfo.InvariantCulture),
                    Status = reader.GetString(7),
                    StatusMessage = NullableString(reader, 8),
                    Attributes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.GetString(9))!,
                    Events = JsonSerializer.Deserialize<List<SpanEvent>>(reader.GetString(10), SpanJson)!,
                    Links = JsonSerializer.Deserialize<List<SpanLink>>(reader.GetString(11), SpanJson)!,
                    Service = NullableString(reader, 12),
                    Environment = NullableString(reader, 13),
                    Resource = (Dictionary<string, string>)reader.GetValue(14),
                    IngestedAt = Utc(reader.GetValue(15)),
                    ApiKeyId = reader.IsDBNull(16) ? null : Convert.ToUInt32(reader.GetValue(16), CultureInfo.InvariantCulture),
                    ErrorGroup = NullableString(reader, 17),
                });
            }

            return spans;
        }, settings, smallSortBlocks: true, cancellationToken);
    }

    // Which copy of a span stored more than once counts (the waterfall and the trace list agree): the first ingested;
    // the rest only breaks ties, and copies equal in all of these summarize the same. As the embedded store's.
    private const string FirstCopyOrder =
        "ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST";

    /// <inheritdoc />
    /// <remarks>
    /// The ids of traces with a matching span in range, then every span of those traces (any start), so a trace that
    /// straddles the range is summarized whole, like <see cref="GetTraceAsync"/>. A span stored twice counts once, as the
    /// copy <see cref="GetTraceAsync"/> returns, for the summary as well as for the filter and range. That copy is kept by
    /// a sort of every span of the candidate traces (every span in range without a filter), which, with the aggregation
    /// by trace, spills to disk past <see cref="TraceSpillBytes"/>. What still grows with the spans: the candidate ids, a
    /// LIMIT BY key per span and, merging a spilled sort, a block per file (#321). (A GROUP BY with argMin, as the service
    /// map keeps its copies, measured four to ten times slower, and four times the memory without spilling.) The filter
    /// is written twice, for the candidates and for each first copy; a filter of at least
    /// <see cref="OldAnalyzerFilterSql"/> characters of SQL runs with ClickHouse's old analyzer, which analyses one at the
    /// length limit five to ten times faster (#210). The query is killed on cancel.
    /// </remarks>
    public async Task<IReadOnlyList<TraceSummary>> ListTracesAsync(TraceSearch search, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(search.From, search.To, parameters, "start");
        var oldAnalyzer = false;
        if (search.Filter is not null)
        {
            var tql = SqlTranslator.Translate(search.Filter, ClickHouseDialect.Instance, target: TqlTarget.Spans, now: search.Now);
            conditions.Add(tql.Sql);
            oldAnalyzer = tql.Sql.Length >= OldAnalyzerFilterSql;
            AddParameters(parameters, tql.Parameters);
        }

        parameters.AddParameter("limit", search.Limit);
        var order = search.Sort == TraceSort.Duration ? "trace_duration DESC, trace_id" : "trace_start DESC, trace_id DESC";
        // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query.
        // Candidates: traces with a matching span in range (any copy). Then their spans, each once (the copy the
        // waterfall shows), and the traces where one of those still matches. The root is the parentless span, else the
        // earliest: argMin over (has parent, start); a tuple value, so a root without a service doesn't take a child's.
        // Durations are summed in 128 bits, then capped to 64.
        var sql =
            $$"""
            SELECT trace_id,
                   min(start) AS trace_start,
                   toInt64(least(max(toInt128(toUnixTimestamp64Nano(start)) + duration_ns) - toInt128(toUnixTimestamp64Nano(min(start))),
                                 toInt128(9223372036854775807))) AS trace_duration,
                   argMin(tuple(name, service), tuple(parent_span_id IS NOT NULL, start)) AS root,
                   count() AS span_count,
                   countIf(status = 'Error') AS error_count,
                   max(parent_span_id IS NULL) AS has_root
            FROM (
                SELECT trace_id, span_id, parent_span_id, name, service, start, duration_ns, status,
                       {{(conditions.Count == 0 ? "true" : $"({string.Join(" AND ", conditions)})")}} AS is_match
                FROM spans
                WHERE trace_id IN (
                    SELECT DISTINCT trace_id FROM spans
                    {{(conditions.Count == 0 ? "" : "WHERE " + string.Join(" AND ", conditions))}}
                )
                ORDER BY trace_id, span_id, {{FirstCopyOrder}}
                LIMIT 1 BY trace_id, span_id
            )
            GROUP BY trace_id
            HAVING max(is_match)
            ORDER BY {{order}}
            LIMIT {limit:UInt32}
            """;

        // The first-copy sort spills once one of its streams holds more than its share of TraceSpillBytes, whatever
        // the server's free memory (ReadSpillingSortAsync); the outer ORDER BY keeps only the LIMIT's rows.
        var settings = new Dictionary<string, object>
        {
            ["max_bytes_before_external_group_by"] = TraceSpillBytes,
            ["max_bytes_before_external_sort"] = TraceSpillBytes,
        };
        if (oldAnalyzer)
        {
            settings["allow_experimental_analyzer"] = 0;
        }

        AddTwoLevelAggregation(settings);
        return await ReadSpillingSortAsync(sql, parameters, async reader =>
        {
            var traces = new List<TraceSummary>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var root = (System.Runtime.CompilerServices.ITuple)reader.GetValue(3);
                traces.Add(new TraceSummary(
                    reader.GetString(0),
                    Utc(reader.GetValue(1)),
                    Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                    (string)root[0]!,
                    root[1] as string,
                    Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                    Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
                    Convert.ToBoolean(reader.GetValue(6), CultureInfo.InvariantCulture)));
            }

            return traces;
        }, settings, smallSortBlocks: true, cancellationToken);
    }
}
