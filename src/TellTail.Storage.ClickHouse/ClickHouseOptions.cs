namespace TellTail.Storage.ClickHouse;

/// <summary>ClickHouse backend settings, bound from <c>Storage:ClickHouse</c> (used when <c>Storage:Provider</c> is <c>ClickHouse</c>).</summary>
public sealed class ClickHouseOptions
{
    public const string SectionName = "Storage:ClickHouse";

    /// <summary>The spill limits' default: 512 MiB.</summary>
    public const long DefaultSpillBytes = 512L * 1024 * 1024;

    /// <summary>The least spill limit an operator may set, but for 0 (1 MiB).</summary>
    public const long MinSpillBytes = 1024 * 1024;

    /// <summary>The spilled sorts' block size by default: 1 MiB (ClickHouse's own is 16 MiB).</summary>
    public const long DefaultSpilledSortBlockBytes = 1024 * 1024;

    /// <summary>The least spilled-sort block size an operator may set, but for 0 (64 KiB).</summary>
    public const long MinSpilledSortBlockBytes = 64 * 1024;

    /// <summary>
    /// Driver connection string, e.g. <c>Host=localhost;Port=8123;Database=telltail;Username=default;Password=...</c>.
    /// The database is created if missing.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// Past this many bytes, a trace search's sort that keeps each span's first copy and its aggregation by trace, and
    /// the waterfall's sort of a trace's spans, spill to disk (<c>max_bytes_before_external_sort</c> and
    /// <c>max_bytes_before_external_group_by</c>; a sort's limit is shared among the query's threads). 0 sends no limit,
    /// so the server's own settings decide. Otherwise at least <see cref="MinSpillBytes"/>.
    /// </summary>
    public long TraceSpillBytes { get; set; } = DefaultSpillBytes;

    /// <summary>
    /// The same for the service performance queries (services, operations, latency histogram and series): the
    /// aggregations that keep one copy of each request and gather the rows, and the sort that ranks the rows.
    /// </summary>
    public long ServicePerformanceSpillBytes { get; set; } = DefaultSpillBytes;

    /// <summary>The same for the service map: its aggregations and the sort under its window.</summary>
    public long ServiceMapSpillBytes { get; set; } = DefaultSpillBytes;

    /// <summary>
    /// The size of the blocks a spilled sort writes and merges back (<c>prefer_external_sort_block_bytes</c>; at least
    /// 128 rows a block either way) in trace search, the waterfall, the service map, the ranked service performance lists
    /// and metric queries: merging holds one block per spilled file. 0 leaves ClickHouse's default (16 MiB). Otherwise at least
    /// <see cref="MinSpilledSortBlockBytes"/>.
    /// </summary>
    public long SpilledSortBlockBytes { get; set; } = DefaultSpilledSortBlockBytes;

    /// <summary>
    /// ClickHouse settings sent with every read (searches, aggregates, traces, metrics, profiles, alerts, event usage; not its reads of system tables), by name: such as
    /// <c>max_threads</c>, <c>priority</c>, <c>max_execution_time</c>, <c>max_memory_usage</c>, <c>workload</c> or
    /// <c>profile</c>, to keep one tenant's queries from crowding out the others'. Not sent with writes. Where TellTail sets
    /// the same setting for a read, its own wins. A name written all in capitals is sent in lower case, others as written.
    /// Checked when the store opens: a setting the server or the user's profile refuses fails the store with ClickHouse's
    /// message, as does one that would cut reads short without an error.
    /// </summary>
    public Dictionary<string, string> QuerySettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The most threads (<c>max_threads</c>) trace search, the waterfall, the service map and the ranked service
    /// performance lists run on, where the server would run them on more. 0 (the default): enough that each thread's
    /// share of the read's spill limit is at least 64 MiB, but no fewer than 4 (8 at 512 MiB). A positive number: that
    /// many, whatever the limit (the user's <c>max_threads</c>, the server's cores by default, or more turns the cap
    /// off). A sort's limit is shared among the query's threads, and merging its spilled files back holds a block and a
    /// read buffer per file, so without a cap the peak grows with the cores. Nothing is sent for a read without a limit
    /// (its option at 0).
    /// </summary>
    public int SpillThreads { get; set; }

    /// <summary>What is wrong with these settings, one line each (none when they are valid).</summary>
    public IEnumerable<string> Validate()
    {
        foreach (var (name, value) in new[]
        {
            (nameof(TraceSpillBytes), TraceSpillBytes),
            (nameof(ServicePerformanceSpillBytes), ServicePerformanceSpillBytes),
            (nameof(ServiceMapSpillBytes), ServiceMapSpillBytes),
        })
        {
            if (value != 0 && value < MinSpillBytes)
            {
                yield return $"{SectionName}:{name} must be 0 (no limit of TellTail's: the server's settings decide) or at least {MinSpillBytes} (1 MiB); it is {value}.";
            }
        }

        if (SpilledSortBlockBytes != 0 && SpilledSortBlockBytes < MinSpilledSortBlockBytes)
        {
            yield return $"{SectionName}:{nameof(SpilledSortBlockBytes)} must be 0 (ClickHouse's default) or at least {MinSpilledSortBlockBytes} (64 KiB); it is {SpilledSortBlockBytes}.";
        }

        foreach (var name in QuerySettings.Keys.Where(n => n.Length == 0 || n.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
        {
            yield return $"{SectionName}:{nameof(QuerySettings)}: '{name}' isn't a ClickHouse setting name (letters, digits and _).";
        }

        // The HTTP interface reads these as the request's own parameters, not settings: a database here could point every
        // read (a tenant's too) somewhere other than the connection string's, a param_ one collide with a bound value.
        foreach (var name in QuerySettings.Keys.Where(n => RequestParameters.Contains(n, StringComparer.OrdinalIgnoreCase)
            || n.StartsWith("param_", StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{SectionName}:{nameof(QuerySettings)}: {name.ToLowerInvariant()} is a parameter of ClickHouse's HTTP interface, not a setting; the connection string has the database and the user.";
        }

        // A limit that breaks off (break: returns what it has read so far; any: aggregates only the keys it has) instead
        // of failing, or a cap on every read's rows, would cut results short without a word: searches, aggregates and
        // alert rules alike.
        foreach (var (name, value) in QuerySettings.Where(s => (s.Key.EndsWith("_overflow_mode", StringComparison.OrdinalIgnoreCase)
                || s.Key.EndsWith("_overflow_mode_leaf", StringComparison.OrdinalIgnoreCase))
            && !s.Value.Trim().Equals("throw", StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{SectionName}:{nameof(QuerySettings)}: {name.ToLowerInvariant()}={value.Trim()} would cut results (and alert rules' counts) short without saying so; leave it at throw.";
        }

        foreach (var name in QuerySettings.Keys.Where(n => n.Equals("limit", StringComparison.OrdinalIgnoreCase) || n.Equals("offset", StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{SectionName}:{nameof(QuerySettings)}: {name.ToLowerInvariant()} would cut every read's rows short without saying so; use Query:MaxRows.";
        }

        foreach (var name in QuerySettings.Where(s => RowFilters.Contains(s.Key, StringComparer.OrdinalIgnoreCase) && s.Value.Trim() is not ("" or "{}" or "[]"))
            .Select(s => s.Key))
        {
            yield return $"{SectionName}:{nameof(QuerySettings)}: {name.ToLowerInvariant()} would leave rows out of every read without saying so; use a signal or an API key's filter.";
        }

        if (SpillThreads < 0)
        {
            yield return $"{SectionName}:{nameof(SpillThreads)} must be 0 (a cap that follows the spill limit: at least 64 MiB a thread, at least 4 threads) or a number of threads; it is {SpillThreads}.";
        }
    }

    /// <summary>Settings that filter every read's rows (refused: results would be short without a word).</summary>
    internal static readonly string[] RowFilters = ["additional_table_filters", "additional_result_filter"];

    /// <summary>
    /// The HTTP interface's own request parameters (refused: they aren't settings; <c>param_*</c> too). <c>quota_key</c>
    /// is left: keying a quota is what an operator would send it for.
    /// </summary>
    internal static readonly string[] RequestParameters =
    [
        "database", "user", "password", "role", "query", "query_id", "session_id", "session_timeout", "session_check",
        "close_session", "default_format", "compress", "decompress", "buffer_size", "wait_end_of_query", "stacktrace",
        "client_protocol_version",
    ];
}
