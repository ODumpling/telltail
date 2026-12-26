using System.Globalization;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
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
    /// <see cref="ClickHouseOptions.TraceSpillBytes"/>; 0 sends no limit (the server's settings decide). Settable so
    /// tests run the spilling paths on a few spans.
    /// </summary>
    internal long TraceSpillBytes { get; set; } = ClickHouseOptions.DefaultSpillBytes;

    /// <summary>
    /// Tests: the most bytes a trace search's candidate ids may take (<see cref="CandidateSetSetting"/>; 0 sends none) in
    /// place of <see cref="TraceSpillBytes"/>, so a sort spilling at a few KiB doesn't refuse a few thousand candidates.
    /// </summary>
    internal long? CandidateSetBytes { get; set; }

    /// <summary>
    /// Tests: the query memory past which a trace search's candidate ids spill to disk (<see cref="ExternalSetSetting"/>,
    /// from ClickHouse 26.10; 0 sends none) in place of <see cref="ExternalSetThreshold"/> of their cap, so a few thousand
    /// candidates spill (uncapped with <see cref="CandidateSetBytes"/> at 0).
    /// </summary>
    internal long? ExternalSetBytes { get; set; }

    /// <summary>
    /// From this many characters of filter SQL, a trace search's filter is heavy (#210): the query writes it once, for
    /// each first copy, rather than also to pick the candidate traces (which are then every trace with a span in range),
    /// and the search runs one at a time on each TellTail node. Analysing a filter that reads attributes hundreds of
    /// times up to the length limit is most of such a search's time and memory, whatever the spans: written twice, the
    /// heaviest (a % a % ... = b chains, 1.7 MB of SQL each) took up to 14.2 s and 1.8 GiB on ClickHouse 26.11, and over
    /// the 30 s timeout on 25.8; once, 5.7 s and 0.9 GiB on 26.11. Filters up to the limit that read each path once
    /// (aN = N, 257 KiB) are lighter, and keep the candidates' pruning; aN &gt; aN+1 (515.8 KiB) is past it. A filter
    /// that reads its paths over and over (<see cref="RepeatedPathReads"/>) is heavy from
    /// <see cref="HeavyRepeatedTraceFilterSql"/>.
    /// </summary>
    internal const int HeavyTraceFilterSql = 512 * 1024;

    /// <summary>
    /// From this many characters of SQL, a filter that reads its paths over and over (<see cref="RepeatedPathReads"/>)
    /// is heavy: ClickHouse 25.8's new analyzer took several times as long per character of SQL on those as on the
    /// others. Written twice on 25.8, 9 copies of a % a % ... = b (1,175 characters, 499 KiB) took 18.7 s, 5 copies
    /// (277 KiB) 10.3 s, and a = N up to the limit (318 KiB) 5.1 s. Smaller ones, such as `http.route` = @Name up to
    /// the limit (133 KiB, 1.7 s), keep the candidates' pruning.
    /// </summary>
    internal const int HeavyRepeatedTraceFilterSql = 256 * 1024;

    /// <summary>
    /// How many times, on average, a filter reads each of its paths (<see cref="TqlTree.PathReads"/>) for its searches to
    /// count as reading them over and over (and so to be heavy from <see cref="HeavyRepeatedTraceFilterSql"/>).
    /// </summary>
    internal const int RepeatedPathReads = 8;

    /// <summary>
    /// A heavy filter that reads its paths over and over (<see cref="RepeatedPathReads"/>), and reads at most this many
    /// different paths, also asks for ClickHouse's old analyzer (<see cref="OldAnalyzerSetting"/>; before 26.9). On 25.8,
    /// with the filter written once, the old analyzer was 3.7, 7.5 and over 4.4 times as fast as the new one on a = b,
    /// a[*][?].b[*][?] = 1 and a % a % ... = b (2 to 5 paths, 585 to 992 reads a path), and turned the shapes this gate
    /// made heavy from 5.1 to 18.7 s into 0.6 to 2.3 s. But its time grows with the different expressions a filter
    /// repeats: a modulo chain over 17 paths (18 different chains) ran past 100 s on it, against 22.6 s on the new one,
    /// and it was slower on filters that read most paths once or twice (a0 &gt; a1, a0 = 0, a0[?] = b0). Hence the
    /// bound: the most paths of the shapes it was measured faster on (a[*][?].b[*][?]). The translator's SQL keeps to what
    /// the old analyzer binds right (no lambda reuses the name of one it sits inside).
    /// </summary>
    internal const int OldAnalyzerPaths = 5;

    /// <summary>
    /// Whether a trace filter (<paramref name="filter"/>, <paramref name="sqlLength"/> characters of SQL) is heavy
    /// (<see cref="HeavyTraceFilterSql"/>, <see cref="HeavyRepeatedTraceFilterSql"/>) and, if so, whether its search
    /// asks for the old analyzer (<see cref="OldAnalyzerPaths"/>).
    /// </summary>
    internal static (bool Heavy, bool OldAnalyzer) TraceFilterWeight(TqlNode filter, int sqlLength)
    {
        var (reads, paths) = filter.PathReads();
        var repeated = paths > 0 && reads >= RepeatedPathReads * paths;
        var heavy = sqlLength >= HeavyTraceFilterSql || (sqlLength >= HeavyRepeatedTraceFilterSql && repeated);
        return (heavy, heavy && repeated && paths <= OldAnalyzerPaths);
    }

    // MEMORY_LIMIT_EXCEEDED.
    private const int MemoryLimitExceeded = 241;

    // One heavy trace search at a time on this node (see HeavyTraceFilterSql). A search waits for its turn within its own
    // timeout (Query:Timeout counts the wait), and one cancelled or timed out while it waits takes no turn. A search
    // cancelled while it runs gives its turn up at once, though its query may run on in ClickHouse for a while: the kill
    // is asynchronous, and ClickHouse checks for it between stages (analysing the filter is one), so the next heavy
    // search can overlap the end of it.
    private readonly SemaphoreSlim _heavyTraceSearches = new(1, 1);

    /// <summary>Tests: 1 while no heavy trace search runs on this node, 0 while one does.</summary>
    internal int HeavyTraceSearchesFree => _heavyTraceSearches.CurrentCount;

    /// <summary>
    /// Tests: called with each trace search query's id and settings as it is sent (more than one per search when the
    /// server refuses a setting), to find it in system.query_log. Internal, and unset outside tests.
    /// </summary>
    internal Action<string, IReadOnlyDictionary<string, object>>? TraceSearchSent { get; set; }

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
    /// response) is returned once, the first ingested (<see cref="FirstCopyOrder"/>; copies equal in all of it, by
    /// <see cref="CopyTieBreak"/>), as trace search keeps them (<see cref="FirstCopies"/>): with the window where LIMIT 1 BY
    /// holds a key per span until the query ends (before 26.8), as a runaway trace of millions of spans would (#349).
    /// Measured on ClickHouse 25.8 (the median of 200 runs after 20 warm-ups), the window took a 10-span trace 3 to 6 ms
    /// longer than LIMIT 1 BY and a 10,000-span trace 1.1 to 1.3 times as long, within #349's rule for using it on every
    /// trace (10 ms, 1.5 times); spilling at 32 MiB, a 2.5-million-span trace peaked at 233 to 319 MiB against 614 to
    /// 642 MiB with LIMIT 1 BY (<c>ClickHouseSpillMemoryTests</c>).
    /// </summary>
    public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default) =>
        GetTraceAsync(traceId, limit, null, cancellationToken);

    /// <inheritdoc cref="GetTraceAsync(string, int, CancellationToken)"/>
    /// <remarks>The filter tests the copy of each span that is returned, after the copies are told apart.</remarks>
    public async Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit, Predicate? filter, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("trace_id", traceId);
        parameters.AddParameter("limit", limit);
        var scope = filter is null ? null : SqlTranslator.Translate(filter, ClickHouseDialect.Instance, "scope", TqlTarget.Spans);
        if (scope is not null)
        {
            AddParameters(parameters, scope.Parameters);
        }

        var copies = FirstCopies(SpanColumns, SpanColumns, "FROM spans WHERE trace_id = {trace_id:String}", "span_id", $"{FirstCopyOrder}, {CopyTieBreak}");
        var sql =
            $$"""
            SELECT {{SpanColumns}} FROM (
                {{copies}}
            )
            {{(scope is null ? "" : "WHERE " + scope.Sql)}}
            ORDER BY start, span_id
            LIMIT {limit:UInt32}
            """;

        // A trace sent without end (a runaway loop) can have millions of spans, each with its attributes: the sort that keeps
        // the first copies spills past TraceSpillBytes, whatever the server's free memory (ReadSpillingSortAsync).
        var settings = new Dictionary<string, object>();
        AddSpillLimits(settings, TraceSpillBytes, groupBy: false);
        AddFirstCopySettings(settings);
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
        }, settings, smallSortBlocks: true, cancellationToken, sortByBytes: TraceSpillBytes > 0, threadsFor: TraceSpillBytes);
    }

    /// <summary>
    /// The first copy of each <paramref name="key"/> (each span) of the rows <paramref name="from"/> (a FROM and WHERE
    /// clause) gives, as <paramref name="select"/> (whose columns are named <paramref name="names"/>): the rows sorted by
    /// the key, then <paramref name="order"/>, and of each key the first. On a server that keeps LIMIT BY's first rows of
    /// sorted input as a stream (<see cref="LimitByInOrder"/>), with LIMIT 1 BY, as before; elsewhere, where LIMIT BY keeps
    /// a hash entry per key it saw until the query ends (about 800 MiB over 10 million spans on ClickHouse 25.8), with a
    /// window over the sorted rows that compares each with the one before it (ROWS BETWEEN 1 PRECEDING AND CURRENT ROW,
    /// so it holds a block or two, #321). The window has no partition, so it reads the one sorted stream, as LIMIT BY
    /// does, and its sort spills as any other. Of copies equal in all of the key and order, either keeps the one it sorts
    /// first. The window reads the order's columns from the rows: those not in <paramref name="select"/> are
    /// <paramref name="orderColumns"/>.
    /// </summary>
    private string FirstCopies(string select, string names, string from, string key, string order, string? orderColumns = null)
    {
        if (LimitByInOrder)
        {
            return $"SELECT {select} {from}\nORDER BY {key}, {order} LIMIT 1 BY {key}";
        }

        // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query. The
        // first row (copy_row 1) has no row before it, where lagInFrame gives the type's default.
        return
            $"""
            SELECT {names} FROM (
                SELECT {names}, lagInFrame(tuple({key})) OVER copies AS previous_key, row_number() OVER copies AS copy_row
                FROM (SELECT {select}{(orderColumns is null ? "" : ", " + orderColumns)} {from})
                WINDOW copies AS (ORDER BY {key}, {order} ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)
            )
            WHERE copy_row = 1 OR previous_key != tuple({key})
            """;
    }

    // The settings of a query that keeps first copies with FirstCopies: without LimitByInOrder, what follows the window runs
    // on its one stream (a window without a partition gives one), so an aggregation after it holds AggregationSpillKeys
    // keys once rather than once per thread before it spills, and a sort spilling there gets the whole limit.
    private void AddFirstCopySettings(Dictionary<string, object> settings)
    {
        if (!LimitByInOrder)
        {
            settings[AfterWindowThreadsSetting] = 0;
        }
    }

    // A query's spill limits at bytes: its sorts' and its aggregations' (groupBy), none at 0 (the server's settings decide).
    private static void AddSpillLimits(Dictionary<string, object> settings, long bytes, bool groupBy = true)
    {
        if (bytes > 0)
        {
            settings["max_bytes_before_external_sort"] = bytes;
            if (groupBy)
            {
                settings["max_bytes_before_external_group_by"] = bytes;
            }
        }
    }

    // Which copy of a span stored more than once counts (the waterfall and the trace list agree, and the list's filter
    // tests it, but for copies equal in all of these): the first ingested; the rest only breaks ties, and copies equal in
    // all of these summarize the same, though a filter may find one the waterfall (CopyTieBreak) doesn't show. As the embedded store's.
    private const string FirstCopyOrder =
        "ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST";

    // The waterfall's last tie-break, between copies equal in all of FirstCopyOrder (#320): the columns it leaves out, so
    // the copy shown doesn't depend on how the sort runs. A map by its keys, then its values (each in the order stored).
    // As the embedded store's. The trace list leaves it out: it summarizes only FirstCopyOrder's columns, which such
    // copies share, and the tie-break would have it sort every candidate span's attributes, events and links.
    private const string CopyTieBreak =
        "kind, status_message NULLS LAST, environment NULLS LAST, api_key_id NULLS LAST, error_group NULLS LAST, " +
        "attributes, events, links, mapKeys(resource), mapValues(resource)";

    /// <inheritdoc />
    /// <remarks>
    /// The ids of traces with a matching span in range, then every span of those traces (any start), so a trace that
    /// straddles the range is summarized whole, like <see cref="GetTraceAsync(string, int, CancellationToken)"/>. A span stored twice counts once, as the
    /// copy <see cref="GetTraceAsync(string, int, CancellationToken)"/> returns, for the summary as well as for the filter and range (of copies alike in
    /// all of <see cref="FirstCopyOrder"/>, any one: they summarize the same, but the filter may test another than the
    /// waterfall shows). That copy is kept from a sort of every span of the candidate traces (every span in range without
    /// a filter; <see cref="FirstCopies"/>), which, with the aggregation by trace, spills to disk past
    /// <see cref="TraceSpillBytes"/>; on a server whose aggregations don't measure their own size, the aggregation spills
    /// by its keys (<see cref="SpillAggregationsByKeys"/>), on one thread. What still grows with the data: the candidate
    /// ids (a set of every candidate trace's id: newest first, a light search reads the newest of them first,
    /// <see cref="TraceSearchWindowSteps"/>; past <see cref="TraceSpillBytes"/> in memory the search is refused,
    /// <see cref="CandidateSetSetting"/>, but from ClickHouse 26.10 the set spills to disk once the query holds about
    /// it or would with its next block, <see cref="ExternalSetThreshold"/>, and is refused only at about 5 times as many
    /// ids, 16 bytes an id) and, merging a spilled sort, a block and a read buffer per file (the sorted spans over the
    /// limit's share of a thread). (A GROUP BY with argMin, as the service map keeps its copies,
    /// measured four to ten times slower, and four times the memory without spilling.) The filter
    /// is written twice, for the candidates and for each first copy; a heavy one (<see cref="TraceFilterWeight"/>)
    /// only for each first copy, the candidates being every trace with a span in range, and it waits for the node's
    /// heavy search before it to end (#210). Over a range dense with spans, a heavy filter that finds few traces then
    /// sorts and summarizes every trace in range, as a search without a filter does, and tests the filter on each first
    /// copy, as the candidates' query of a light one tests it on each span in range: a = b up to the length limit took
    /// 12.4 s over 20,002 spans on ClickHouse 25.8, 9.8 s of it testing them, against 1.8 s over two spans and 34 ms for
    /// the same range without a filter. The query is killed on cancel.
    /// </remarks>
    public async Task<IReadOnlyList<TraceSummary>> ListTracesAsync(TraceSearch search, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(search.From, search.To, parameters, "start");
        // The candidates' conditions: the filter's too, unless it is heavy (then the range's alone).
        var candidates = conditions.ToList();
        var heavy = false;
        var oldAnalyzer = false;
        if (search.Filter is not null)
        {
            var tql = SqlTranslator.Translate(search.Filter, ClickHouseDialect.Instance, target: TqlTarget.Spans, now: search.Now);
            conditions.Add(tql.Sql);
            (heavy, oldAnalyzer) = TraceFilterWeight(search.Filter, tql.Sql.Length);
            if (!heavy)
            {
                candidates.Add(tql.Sql);
            }

            AddParameters(parameters, tql.Parameters);
        }

        // The caller's scope: only spans within it are matched (candidates), summarized or the root (in_scope, below).
        var inScope = "true";
        if (search.Scope is not null)
        {
            var scope = SqlTranslator.Translate(search.Scope, ClickHouseDialect.Instance, "scope", TqlTarget.Spans, now: search.Now);
            // A heavy one (TraceFilterWeight) is written once too: the candidates are then not narrowed by it, only their spans.
            var (heavyScope, oldAnalyzerScope) = TraceFilterWeight(search.Scope, scope.Sql.Length);
            (heavy, oldAnalyzer) = (heavy || heavyScope, oldAnalyzer || oldAnalyzerScope);
            if (!heavyScope)
            {
                candidates.Add(scope.Sql);
            }

            inScope = scope.Sql;
            AddParameters(parameters, scope.Parameters);
        }

        parameters.AddParameter("limit", search.Limit);
        var newestFirst = search.Sort != TraceSort.Duration;
        var order = newestFirst ? "trace_start DESC, trace_id DESC" : "trace_duration DESC, trace_id";
        // Newest first, the candidates are read from the newest window that fills the page (TraceSearchWindowSteps): its
        // start bounds the candidates alone, the range still decides what matches (is_match). Not for a heavy search:
        // its query's analysis, up to most of the query timeout, would be paid again for each window.
        var now = search.Now ?? Time.GetUtcNow();
        var windows = newestFirst && !heavy && TraceSearchWindows && search.Limit > 0
            ? TraceSearchWindowStarts(search.From, search.To is { } to && to < now ? to : now)
            : [];
        string Sql(DateTimeOffset? windowStart)
        {
            var candidatesIn = windowStart is { } start
                ? [.. candidates, $"start >= {ClickHouseDialect.Bound("{window_from:DateTime64(9, 'UTC')}", start)}"]
                : candidates;
            // The candidates' ids, not DISTINCT: IN keeps each once in its set, which CandidateSetSetting caps. A DISTINCT
            // would hold them all again, uncapped, so the query could pass its memory limit before the cap refuses it.
            var copies = FirstCopies(
                "trace_id, span_id, parent_span_id, name, service, start, duration_ns, status, "
                    + $"{(conditions.Count == 0 ? "true" : $"({string.Join(" AND ", conditions)})")} AS is_match, ({inScope}) AS in_scope",
                "trace_id, span_id, parent_span_id, name, service, start, duration_ns, status, is_match, in_scope",
                $"""
                FROM spans
                WHERE trace_id IN (
                    SELECT trace_id FROM spans
                    {(candidatesIn.Count == 0 ? "" : "WHERE " + string.Join(" AND ", candidatesIn))}
                )
                """,
                "trace_id, span_id", FirstCopyOrder, orderColumns: "ingested_at");
            return Summaries(copies, order);
        }

        // The first-copy sort spills once one of its streams holds more than its share of TraceSpillBytes, whatever
        // the server's free memory (ReadSpillingSortAsync); the outer ORDER BY keeps only the LIMIT's rows.
        var settings = new Dictionary<string, object>();
        AddSpillLimits(settings, TraceSpillBytes);
        AddFirstCopySettings(settings);
        AddAggregationSpill(settings, TraceSpillBytes);
        AddTwoLevelAggregation(settings);
        if (heavy)
        {
            await _heavyTraceSearches.WaitAsync(cancellationToken);
        }

        try
        {
            // Each window in turn, then the whole range: a page of the limit's traces whose last starts in the window is
            // the whole range's (TraceSearchPageIsFinal).
            foreach (var start in windows)
            {
                var windowed = new ClickHouseParameterCollection();
                foreach (var parameter in parameters.Cast<ClickHouseDbParameter>())
                {
                    windowed.AddParameter(parameter.ParameterName, parameter.Value);
                }

                windowed.AddParameter("window_from", Microseconds(start));
                var page = await ReadTraceSummariesAsync(Sql(start), windowed, settings, oldAnalyzer, cancellationToken);
                if (TraceSearchPageIsFinal(page, search.Limit, start))
                {
                    return page;
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            return await ReadTraceSummariesAsync(Sql(null), parameters, settings, oldAnalyzer, cancellationToken);
        }
        catch (ClickHouseServerException e) when (heavy && ServerErrorCode(e) == MemoryLimitExceeded && !OthersMemory(e.Message))
        {
            // Analysing the filter alone can take most of a GiB (HeavyTraceFilterSql), and the candidates are every trace
            // with a span in range, whose ids ClickHouse holds in memory: a server with less to give a query refuses it,
            // which a 400 says rather than a server error. Not the user's or the server's memory used up by other queries
            // too: that passes on, a 503 busy at the query endpoints (QueryLimits).
            throw new QueryTooLargeException(
                "The filter is too large for ClickHouse to run over this time range within the memory it gives one query. Shorten the filter or narrow the time range, then try again.");
        }
        catch (ClickHouseServerException e) when (ServerErrorCode(e) == SetSizeLimitExceeded)
        {
            // The candidate trace ids passed CandidateSetSetting (TraceSpillBytes): in memory, on a server that doesn't
            // spill them (before 26.10, or a profile that forbids ExternalSetSetting), or spilled, at about 5 times as
            // many (16 bytes an id counted): a bounded refusal, a 400, rather than a set that grows with the traces in
            // range.
            throw new QueryTooLargeException(TooManyTraces);
        }
        finally
        {
            if (heavy)
            {
                _heavyTraceSearches.Release();
            }
        }
    }

    /// <summary>The refusal of a trace search whose candidate trace ids pass <see cref="CandidateSetSetting"/>.</summary>
    internal const string TooManyTraces = "Too many traces in this time range; narrow it or add a filter.";

    // SET_SIZE_LIMIT_EXCEEDED: a set (the candidate trace ids) past max_bytes_in_set, with set_overflow_mode 'throw'.
    private const int SetSizeLimitExceeded = 191;

    /// <summary>
    /// The windows a newest-first trace search reads its candidates from before the whole range (#349): the last 15
    /// minutes of the range, then 2 hours, then a day. A trace whose matching spans all start before a window's start
    /// starts before it too, so a page of the search's limit whose last trace starts in the window is the whole range's
    /// (<see cref="TraceSearchPageIsFinal"/>); otherwise the next, wider window, then the whole range as before. A window
    /// as wide as the range or wider is skipped, and so are the wider ones: at most three queries more. Each holds the ids
    /// of the traces with a matching span in its window, rather than in the range. Longest first has no such bound, and a
    /// heavy search (<see cref="TraceFilterWeight"/>) reads the range alone: each window would analyse its filter again.
    /// The windows end at the range's end or now, whichever is earlier: few spans start ahead of now to fill them (and
    /// any that do are still candidates, a window having no end).
    /// </summary>
    internal static readonly TimeSpan[] TraceSearchWindowSteps = [TimeSpan.FromMinutes(15), TimeSpan.FromHours(2), TimeSpan.FromDays(1)];

    /// <summary>
    /// Whether newest-first trace searches read their candidates by <see cref="TraceSearchWindowSteps"/> (on); off reads
    /// the whole range at once. Settable so tests measure one query.
    /// </summary>
    internal bool TraceSearchWindows { get; set; } = true;

    /// <summary>
    /// The starts of the windows (<see cref="TraceSearchWindowSteps"/>) a newest-first search of the range from
    /// <paramref name="from"/> (null: none) to <paramref name="end"/> (the earlier of its end and now) reads, narrowest first,
    /// in whole microseconds (as the bound is sent): those after <paramref name="from"/>.
    /// </summary>
    internal static IReadOnlyList<DateTimeOffset> TraceSearchWindowStarts(DateTimeOffset? from, DateTimeOffset end)
    {
        var starts = new List<DateTimeOffset>(TraceSearchWindowSteps.Length);
        foreach (var width in TraceSearchWindowSteps)
        {
            // A window from 1970 or before holds every stored span (ingest refuses starts before), so it is the range's.
            if (end - DateTimeOffset.UnixEpoch <= width)
            {
                break;
            }

            var start = end.ToUniversalTime() - width;
            start = new DateTimeOffset(start.UtcTicks - start.UtcTicks % 10, TimeSpan.Zero);
            if (start <= from)
            {
                break;
            }

            starts.Add(start);
        }

        return starts;
    }

    /// <summary>
    /// Whether a page read from the candidates of the window from <paramref name="windowStart"/> is the whole range's
    /// (<see cref="TraceSearchWindowSteps"/>): it holds <paramref name="limit"/> traces and the last starts in the window.
    /// A trace with no matching span in the window starts before it, so after every trace on the page.
    /// </summary>
    internal static bool TraceSearchPageIsFinal(IReadOnlyList<TraceSummary> page, int limit, DateTimeOffset windowStart) =>
        limit > 0 && page.Count >= limit && page[^1].Start >= windowStart;

    // The trace summaries (newest first or longest first, by order) of the first copies copies gives, and of the traces
    // where one of those still matches.
    // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query.
    // Candidates: traces with a matching span in range (any copy). Then their spans, each once (first by
    // FirstCopyOrder: the copy the waterfall shows, but of copies tied on it, any one, which summarizes the same but
    // may differ in what the filter tests, such as attributes), and the traces where one of those still matches. The
    // root is the parentless span, else the earliest; of those that start together, the lowest span id (each span is
    // there once, #320): argMin over (has parent, start, span id), as the embedded store's; a tuple value, so a root
    // without a service doesn't take a child's. Durations are summed in 128 bits, then capped to 64.
    private static string Summaries(string copies, string order) =>
            $$"""
            SELECT trace_id,
                   min(start) AS trace_start,
                   toInt64(least(max(toInt128(toUnixTimestamp64Nano(start)) + duration_ns) - toInt128(toUnixTimestamp64Nano(min(start))),
                                 toInt128(9223372036854775807))) AS trace_duration,
                   argMin(tuple(name, service), tuple(parent_span_id IS NOT NULL, start, span_id)) AS root,
                   count() AS span_count,
                   countIf(status = 'Error') AS error_count,
                   max(parent_span_id IS NULL) AS has_root
            FROM (
                {{copies}}
            )
            WHERE in_scope
            GROUP BY trace_id
            HAVING max(is_match)
            ORDER BY {{order}}
            LIMIT {limit:UInt32}
            """;

    // Reads a trace search's summaries (Summaries), its first-copy sort and aggregation spilling at TraceSpillBytes and its
    // candidate ids refused past it (CandidateSetSetting), or from ClickHouse 26.10 spilled before (ExternalSetSetting).
    private Task<List<TraceSummary>> ReadTraceSummariesAsync(
        string sql, ClickHouseParameterCollection parameters, Dictionary<string, object> settings, bool oldAnalyzer, CancellationToken cancellationToken) =>
        ReadSpillingSortAsync(sql, parameters, async reader =>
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
        }, settings, smallSortBlocks: true, cancellationToken, oldAnalyzer: oldAnalyzer, sending: TraceSearchSent, sortByBytes: TraceSpillBytes > 0,
            threadsFor: TraceSpillBytes, setBytes: CandidateSetBytes ?? TraceSpillBytes,
            externalSetBytes: ExternalSetBytes ?? ExternalSetThreshold(CandidateSetBytes ?? TraceSpillBytes),
            externalSetBudget: (CandidateSetBytes ?? TraceSpillBytes) / 4);
}
