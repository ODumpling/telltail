using System.Text;

namespace TellTail.Query.Sql;

/// <summary>What a storage usage breakdown groups events by.</summary>
public enum UsageGroup
{
    /// <summary><c>service</c> (NULL for events without one).</summary>
    Service,

    /// <summary><c>level</c>.</summary>
    Level,

    /// <summary><c>template_hash</c> (the event type), labeled with a message template of the type.</summary>
    EventType,

    /// <summary>Fixed-width buckets of <c>timestamp</c>, as <c>time(...)</c> buckets them.</summary>
    Time,

    /// <summary>Each of a list of filters (saved signals): events matching it, which may also match others.</summary>
    Filter,
}

public static partial class SqlTranslator
{
    /// <summary>
    /// Bytes <see cref="EventBytes"/> counts for an event's fixed-width columns: its id (16), timestamp and ingest time
    /// (8 each) and event type (4).
    /// </summary>
    public const int FixedEventBytes = 36;

    // Text columns that are never NULL, then nullable ones.
    private static readonly string[] SizedColumns = ["level", "message_template", "message"];
    private static readonly string[] NullableSizedColumns = ["exception", "service", "environment", "trace_id", "span_id", "error_group", "pattern"];

    // A count-only breakdown's bytes: no column read.
    private const string NoBytes = "CAST(0 AS BIGINT)";

    /// <summary>
    /// SQL expression: an event's estimated stored size in bytes, as a 64-bit integer: its text uncompressed (as UTF-8:
    /// level, message template, message, exception, service, environment, trace and span ids, error group, pattern, the attributes' JSON text,
    /// and the keys and values of its resource attributes) plus <see cref="FixedEventBytes"/>. Compression on disk makes
    /// the real share smaller, but the same for every backend: it ranks what fills the store, it doesn't measure files.
    /// </summary>
    public static string EventBytes(ISqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        var sql = new StringBuilder("(").Append(FixedEventBytes);
        foreach (var column in SizedColumns)
        {
            sql.Append(" + ").Append(dialect.ByteLength(column));
        }

        foreach (var column in NullableSizedColumns)
        {
            sql.Append(" + coalesce(").Append(dialect.ByteLength(column)).Append(", 0)");
        }

        return sql.Append(" + ").Append(dialect.ByteLength(AttributesColumn))
            .Append(" + ").Append(dialect.MapByteLength(ResourceColumn)).Append(')').ToString();
    }

    /// <summary>
    /// Translates a usage breakdown by <paramref name="group"/> (not <see cref="UsageGroup.Filter"/>, see
    /// <see cref="TranslateUsageFilters"/>) into a <c>SELECT</c> over <paramref name="source"/> returning one row per group:
    /// the key, its events, their <see cref="EventBytes"/>, then the events and bytes of every group together and the
    /// number of groups (the same on every row: they count the groups the limit leaves out too), then for
    /// <see cref="UsageGroup.EventType"/> the smallest message template of the type. Rows are ordered by time for
    /// <see cref="UsageGroup.Time"/>, else largest first by bytes (<paramref name="byEvents"/>: events), then by key.
    /// </summary>
    /// <param name="source">The relation to read, with the logical event schema (a table name or a subquery).</param>
    /// <param name="conditions">SQL conditions, ANDed (e.g. the time range); their parameters are the caller's.</param>
    /// <param name="limit">Placeholder (or number) for the row limit.</param>
    /// <param name="bucket">For <see cref="UsageGroup.Time"/>: the bucket width (whole milliseconds).</param>
    /// <param name="parameterPrefix">Parameter names are this plus a counter; pick one other parameters of the query don't use.</param>
    /// <param name="includeBytes">
    /// Estimate bytes; when false they are all 0 and the query reads only the key's columns (a count-only scan).
    /// </param>
    public static SqlStatement TranslateUsage(
        UsageGroup group, bool byEvents, ISqlDialect dialect, string source, IReadOnlyList<string> conditions, string limit,
        TimeSpan? bucket = null, string parameterPrefix = "tql", bool includeBytes = true)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        var context = new Context(dialect, parameterPrefix, TqlTarget.Events, null, DateTimeOffset.UtcNow);
        var key = group switch
        {
            UsageGroup.Service => Column(BuiltIn.Service, TqlTarget.Events).Column,
            UsageGroup.Level => Column(BuiltIn.Level, TqlTarget.Events).Column,
            UsageGroup.EventType => Column(BuiltIn.EventType, TqlTarget.Events).Column,
            UsageGroup.Time => context.GroupKey(new TimeBucket(
                bucket ?? throw new ArgumentNullException(nameof(bucket), "A time breakdown needs a bucket width."), default)),
            _ => throw new ArgumentOutOfRangeException(nameof(group), group, "Filters are translated by TranslateUsageFilters."),
        };

        var label = group == UsageGroup.EventType ? $", min({Column(BuiltIn.MessageTemplate, TqlTarget.Events).Column}) AS u_label" : "";
        var order = group switch
        {
            UsageGroup.Time => "u_key ASC",
            _ when byEvents => "u_events DESC, u_bytes DESC, u_key ASC NULLS LAST",
            _ => "u_bytes DESC, u_events DESC, u_key ASC NULLS LAST",
        };

        // Totals over the grouped rows (a window over the subquery, before the limit), so one scan gives both.
        var sql = new StringBuilder()
            .Append("SELECT u_key, u_events, u_bytes, CAST(sum(u_events) OVER () AS BIGINT) AS u_total_events, ")
            .Append("CAST(sum(u_bytes) OVER () AS BIGINT) AS u_total_bytes, CAST(count(*) OVER () AS BIGINT) AS u_groups")
            .Append(label.Length > 0 ? ", u_label" : "")
            .Append(" FROM (SELECT ").Append(key).Append(" AS u_key, CAST(count(*) AS BIGINT) AS u_events, ")
            .Append(includeBytes ? $"CAST(sum({EventBytes(dialect)}) AS BIGINT)" : NoBytes).Append(" AS u_bytes").Append(label)
            .Append(" FROM ").Append(source);
        if (conditions.Count > 0)
        {
            sql.Append(" WHERE ").AppendJoin(" AND ", conditions);
        }

        sql.Append(" GROUP BY u_key) AS u ORDER BY ").Append(order).Append(" LIMIT ").Append(limit);
        return new SqlStatement(sql.ToString(), context.Parameters);
    }

    /// <summary>
    /// Translates a usage breakdown by <paramref name="filters"/> into a <c>SELECT</c> over <paramref name="source"/>
    /// returning one row: the events and <see cref="EventBytes"/> of all events, then for each filter in turn the events
    /// matching it and their bytes. Filters may overlap, so their sums can exceed the total. One scan reads them all.
    /// </summary>
    /// <param name="source">The relation to read, with the logical event schema (a table name or a subquery).</param>
    /// <param name="conditions">SQL conditions, ANDed (e.g. the time range); their parameters are the caller's.</param>
    /// <param name="parameterPrefix">Parameter names are this plus a counter; pick one other parameters of the query don't use.</param>
    /// <param name="columns">Typed columns <paramref name="source"/> has for attribute values (see <see cref="Translate"/>).</param>
    /// <param name="now">The time <c>now()</c> stands for; the current time when null.</param>
    /// <param name="includeBytes">
    /// Estimate bytes; when false they are all 0 and the query reads only the filters' columns (a count-only scan).
    /// </param>
    public static SqlStatement TranslateUsageFilters(
        IReadOnlyList<Predicate> filters, ISqlDialect dialect, string source, IReadOnlyList<string> conditions,
        string parameterPrefix = "tql", AttributeColumns? columns = null, DateTimeOffset? now = null, bool includeBytes = true)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(dialect);
        var context = new Context(dialect, parameterPrefix, TqlTarget.Events, columns, now ?? DateTimeOffset.UtcNow);

        // Each filter is evaluated once per event, in the subquery; the outer query sums its matches.
        var inner = new StringBuilder("SELECT ").Append(includeBytes ? EventBytes(dialect) : NoBytes).Append(" AS u_size");
        var outer = new StringBuilder("SELECT CAST(count(*) AS BIGINT) AS u_events, CAST(coalesce(sum(u_size), 0) AS BIGINT) AS u_bytes");
        for (var i = 0; i < filters.Count; i++)
        {
            inner.Append(", (");
            context.Write(filters[i], inner);
            inner.Append(") AS u_m").Append(i);
            outer.Append(", CAST(coalesce(sum(CASE WHEN u_m").Append(i).Append(" THEN 1 ELSE 0 END), 0) AS BIGINT) AS u_events").Append(i)
                .Append(", CAST(coalesce(sum(CASE WHEN u_m").Append(i).Append(" THEN u_size ELSE 0 END), 0) AS BIGINT) AS u_bytes").Append(i);
        }

        inner.Append(" FROM ").Append(source);
        if (conditions.Count > 0)
        {
            inner.Append(" WHERE ").AppendJoin(" AND ", conditions);
        }

        return new SqlStatement(outer.Append(" FROM (").Append(inner).Append(") AS u").ToString(), context.Parameters);
    }
}
