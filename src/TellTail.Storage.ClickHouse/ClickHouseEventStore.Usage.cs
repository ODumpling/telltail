using System.Globalization;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    /// <summary>
    /// Past this many bytes, a usage breakdown's aggregation by group spills to disk rather than hold every group in
    /// memory (#330). Settable so tests run the spilling path on a few groups.
    /// </summary>
    internal long UsageSpillBytes { get; set; } = 512L * 1024 * 1024;

    // 2^63 - 1, 2^64 and 2^128: an event type's place in the ranking is one UInt256 (see EventTypeUsageAsync).
    private const string MaxInt64 = "9223372036854775807";
    private const string Shift64 = "toUInt256('18446744073709551616')";
    private const string Shift128 = "toUInt256('340282366920938463463374607431768211456')";

    /// <summary>
    /// Breaks down the <c>events</c> table over the time range; the query is killed on cancel. The aggregation by group
    /// spills past <see cref="UsageSpillBytes"/>. Event types, the groups that grow with the data (one per distinct
    /// message template), are ranked without holding them a second time (<see cref="EventTypeUsageAsync"/>); services,
    /// levels and time buckets (at most <see cref="EventUsageQuery.MaxBuckets"/>) are few, and are totalled with windows
    /// over the groups as on embedded storage.
    /// </summary>
    public async Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.By == UsageGroup.EventType)
        {
            return await EventTypeUsageAsync(query, cancellationToken);
        }

        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(query.From, query.To, parameters, "timestamp");
        var statement = query.By == UsageGroup.Filter
            ? SqlTranslator.TranslateUsageFilters(
                query.Filters, ClickHouseDialect.Instance, "events", conditions, now: query.Now, includeBytes: query.IncludeBytes)
            : SqlTranslator.TranslateUsage(
                query.By, query.ByEvents, ClickHouseDialect.Instance, "events", conditions, "{limit:UInt32}", query.Bucket,
                includeBytes: query.IncludeBytes);
        AddParameters(parameters, statement.Parameters);
        if (query.By != UsageGroup.Filter)
        {
            parameters.AddParameter("limit", query.By == UsageGroup.Time ? EventUsageQuery.MaxBuckets : query.Top);
        }

        return await ReadAsync(
            statement.Sql, parameters, reader => EventUsage.ReadAsync(reader, query, (r, i) => Utc(r.GetValue(i)), cancellationToken), cancellationToken,
            settings: UsageSettings());
    }

    // The aggregation by group spills past UsageSpillBytes.
    private Dictionary<string, object> UsageSettings()
    {
        var settings = new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = UsageSpillBytes };
        AddTwoLevelAggregation(settings);
        return settings;
    }

    /// <summary>
    /// The usage breakdown by event type, as <see cref="SqlTranslator.TranslateUsage"/> ranks and totals it, in two reads:
    /// the ranking with the totals, then the labels of the types it keeps.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The ranking: one aggregation over the types gives the totals, the type count and (groupArraySorted) the
    /// <see cref="EventUsageQuery.Top"/> largest. Each type is one UInt256, ordered as its rank is: 2^63 - 1 minus the
    /// first measure (bytes, or events with <see cref="EventUsageQuery.ByEvents"/>; a count or sum of an event's bytes,
    /// never negative) from bit 128, the same of the second from bit 64, then the type (a UInt32). Windows over every type
    /// (OVER (), one partition) held a row per type after the aggregation, spilled or not (#330), and a tuple holding the
    /// label held a copy of it for every type it was given, not only those it kept. Numbers it keeps in an array of their
    /// own, so the ranking holds no more than the aggregation by type before it, which spills past
    /// <see cref="UsageSpillBytes"/>.
    /// </para>
    /// <para>
    /// The labels (the smallest message template of each type, as on embedded storage) are read after, for the kept types
    /// alone. A type whose events are all deleted in between (retention) comes back without one.
    /// </para>
    /// </remarks>
    private async Task<EventUsage> EventTypeUsageAsync(EventUsageQuery query, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(query.From, query.To, parameters, "timestamp");
        var where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        var bytes = query.IncludeBytes ? $"CAST(sum({SqlTranslator.EventBytes(ClickHouseDialect.Instance)}) AS BIGINT)" : "CAST(0 AS BIGINT)";
        var (first, second) = query.ByEvents ? ("u_events", "u_bytes") : ("u_bytes", "u_events");
        var top = query.Top.ToString(CultureInfo.InvariantCulture);
        var sql =
            $"""
            SELECT toUInt32(u_entry % {Shift64}) AS u_key,
                   {MaxInt64} - toInt64(intDiv(u_entry, {Shift64}) % {Shift64}) AS u_second,
                   {MaxInt64} - toInt64(intDiv(u_entry, {Shift128})) AS u_first,
                   u_total_events, u_total_bytes, u_groups
            FROM (
                SELECT CAST(sum(u_events) AS BIGINT) AS u_total_events, CAST(sum(u_bytes) AS BIGINT) AS u_total_bytes,
                       CAST(count() AS BIGINT) AS u_groups,
                       groupArraySorted({top})(
                           toUInt256({MaxInt64} - {first}) * {Shift128} + toUInt256({MaxInt64} - {second}) * {Shift64} + toUInt256(u_key)) AS u_top
                FROM (SELECT template_hash AS u_key, CAST(count() AS BIGINT) AS u_events, {bytes} AS u_bytes FROM events{where} GROUP BY u_key)
            )
            ARRAY JOIN u_top AS u_entry, arrayEnumerate(u_top) AS u_rank
            ORDER BY u_rank
            """;

        var (ranked, total, groups) = await ReadAsync(sql, parameters, async reader =>
        {
            var rows = new List<(uint Key, long First, long Second)>();
            UsageAmount total = new(0, 0);
            var groups = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((Convert.ToUInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
                total = new UsageAmount(Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture));
                groups = Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture);
            }

            return (rows, total, groups);
        }, cancellationToken, settings: UsageSettings());

        var labels = ranked.Count == 0 ? [] : await EventTypeLabelsAsync(query, [.. ranked.Select(r => r.Key)], cancellationToken);
        var result = ranked.Select(r =>
        {
            var (events, size) = query.ByEvents ? (r.First, r.Second) : (r.Second, r.First);
            return new UsageRow((long)r.Key, labels.GetValueOrDefault(r.Key), events, size);
        }).ToList();
        return new EventUsage(total, result, groups);
    }

    // The smallest message template of each of the event types over the query's range.
    private async Task<Dictionary<uint, string>> EventTypeLabelsAsync(EventUsageQuery query, uint[] types, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(query.From, query.To, parameters, "timestamp");
        conditions.Add("template_hash IN {types:Array(UInt32)}");
        parameters.AddParameter("types", types);
        var sql = "SELECT template_hash, min(message_template) FROM events WHERE " + string.Join(" AND ", conditions) + " GROUP BY template_hash";
        return await ReadAsync(sql, parameters, async reader =>
        {
            var labels = new Dictionary<uint, string>(types.Length);
            while (await reader.ReadAsync(cancellationToken))
            {
                labels[Convert.ToUInt32(reader.GetValue(0), CultureInfo.InvariantCulture)] = reader.GetString(1);
            }

            return labels;
        }, cancellationToken);
    }
}
