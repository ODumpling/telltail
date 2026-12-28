using System.Globalization;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

// Metrics: the `metric_points` table (daily partitions, sorted by name, series, time; see ClickHouseSchema).
public sealed partial class ClickHouseEventStore : IMetricStore, IMetricQuery
{
    private const string MetricColumns =
        "timestamp, start_time, name, description, unit, type, temporality, monotonic, series_id, value, " +
        "hist_count, hist_sum, hist_min, hist_max, bounds, bucket_counts, service, environment, attributes, resource, " +
        "scope_name, scope_version, ingested_at, api_key_id";

    private static readonly string[] MetricColumnNames = MetricColumns.Split(", ");

    /// <summary>
    /// Past this many bytes, the aggregations of a metric query spill to disk rather than hold its series or groups in
    /// memory (#320): a <c>last()</c>'s by series, which grows with the series in range, and every one by group, but a
    /// rate's, increase's or histogram count's, sum's or avg's by time alone (see <see cref="MetricGroupByLimit"/>). The
    /// windows of a query of increases get the same limit on their sort, a guard: ClickHouse reads the points in the
    /// table's order (by name, series and time), leaving only points of one series and time to sort.
    /// Settable so tests run the spilling paths on a few points.
    /// </summary>
    internal long MetricSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// Tests: called with each metric query's id and settings as it is sent (more than one per query when the server
    /// refuses a setting). Internal, and unset outside tests.
    /// </summary>
    internal Action<string, IReadOnlyDictionary<string, object>>? MetricQuerySent { get; set; }

    public async Task AppendAsync(IReadOnlyList<MetricPoint> points, CancellationToken cancellationToken = default)
    {
        if (points.Count == 0)
        {
            return;
        }

        var rows = points.Select(p => new object?[]
        {
            Microseconds(p.Timestamp),
            Microseconds(p.StartTime),
            p.Name,
            p.Description,
            p.Unit,
            p.Type.ToString(),
            p.Temporality,
            p.Monotonic,
            p.SeriesId,
            p.Value,
            p.Count,
            p.Sum,
            p.Min,
            p.Max,
            p.Bounds.ToArray(),
            p.BucketCounts.ToArray(),
            p.Service,
            p.Environment,
            AttributesJson(p.Attributes),
            new Dictionary<string, string>(p.Resource),
            p.ScopeName,
            p.ScopeVersion,
            Microseconds(p.IngestedAt),
            p.ApiKeyId,
        });

        await _client.InsertBinaryAsync("metric_points", MetricColumnNames, rows!, InsertOptionsFor(points.Count), cancellationToken);
    }

    public async Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(query.From, query.To, parameters, "timestamp");
        if (query.Name is not null)
        {
            conditions.Add("name = {name:String}");
            parameters.AddParameter("name", query.Name);
        }

        conditions.AddRange(MetricScope(query.Scope, parameters));
        parameters.AddParameter("limit", query.Limit);
        // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query.
        var sql =
            "SELECT name, type, max(unit) AS m_unit, max(description) AS m_description, argMax(temporality, timestamp) AS m_temporality, "
            + "argMax(monotonic, timestamp) AS m_monotonic, count() AS m_points, max(timestamp) AS m_last FROM metric_points"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + " GROUP BY name, type ORDER BY name, type LIMIT {limit:UInt32}";

        return await ReadAsync(sql, parameters, async reader =>
        {
            var metrics = new List<MetricInfo>();
            while (await reader.ReadAsync(cancellationToken))
            {
                metrics.Add(new MetricInfo(
                    reader.GetString(0),
                    Enum.Parse<MetricType>(reader.GetString(1)),
                    NullableString(reader, 2),
                    NullableString(reader, 3),
                    reader.GetString(4),
                    Convert.ToBoolean(reader.GetValue(5), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(6), CultureInfo.InvariantCulture),
                    Utc(reader.GetValue(7))));
            }

            return metrics;
        }, cancellationToken);
    }

    public async Task<MetricAttributes> ListMetricAttributesAsync(MetricAttributeQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(query.From, query.To, parameters, "timestamp");
        conditions.Add("name = {name:String}");
        parameters.AddParameter("name", query.Name);
        conditions.AddRange(MetricScope(query.Scope, parameters));
        parameters.AddParameter("limit", MetricAttributes.SampleSize);
        var sql = $"SELECT attributes, mapKeys(resource) FROM metric_points WHERE {string.Join(" AND ", conditions)} ORDER BY timestamp DESC LIMIT {{limit:UInt32}}";

        return await ReadAsync(sql, parameters, async reader =>
        {
            var attributes = new List<IEnumerable<string>>();
            var resource = new List<IEnumerable<string>>();
            while (await reader.ReadAsync(cancellationToken))
            {
                attributes.Add(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.GetString(0))!.Keys);
                resource.Add(((System.Collections.IEnumerable)reader.GetValue(1)).Cast<object>().Select(k => k.ToString()!).ToList());
            }

            return MetricAttributes.From(attributes, resource);
        }, cancellationToken);
    }

    // A read's scope (MetricListQuery.Scope, MetricAttributeQuery.Scope: a caller's access scope) on the points read.
    private static IEnumerable<string> MetricScope(Predicate? scope, ClickHouseParameterCollection parameters)
    {
        if (scope is null)
        {
            return [];
        }

        var translated = SqlTranslator.Translate(scope, ClickHouseDialect.Instance, "scope", TqlTarget.Metrics);
        AddParameters(parameters, translated.Parameters);
        return [$"({translated.Sql})"];
    }

    public async Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(null, aggregation.To, parameters, "timestamp");
        // A query of increases also reads from ReadFrom (cumulative series' baselines); both bounds prune partitions.
        MetricRangeStart? start = null;
        if (aggregation.From is { } from)
        {
            parameters.AddParameter("from", Microseconds(from));
            string? baseline = null;
            if (aggregation.ReadFrom is { } readFrom && readFrom != from)
            {
                baseline = $"timestamp >= {ClickHouseDialect.Bound("{baseline:DateTime64(9, 'UTC')}", readFrom)}";
                parameters.AddParameter("baseline", Microseconds(readFrom));
            }

            start = new MetricRangeStart($"timestamp >= {ClickHouseDialect.Bound("{from:DateTime64(9, 'UTC')}", from)}", baseline, aggregation.ReadFrom ?? from);
        }

        var statement = SqlTranslator.TranslateMetric(
            aggregation.Query, aggregation.Type, ClickHouseDialect.Instance, "metric_points", conditions, "{limit:UInt32}", now: aggregation.Now, start: start);
        AddParameters(parameters, statement.Parameters);
        parameters.AddParameter("limit", aggregation.RowsToRead);

        // A query of increases sorts the points it reads by series and time for its windows (which hold a point and the
        // one before it, ISqlDialect.PreviousFrame). ClickHouse reads them in that order (the table is sorted by name,
        // series and time, and the name is fixed), so it only finishes the order of a series' points at one time: no sort
        // part was spilled in any test (#320). Its limit, sent as ReadSpillingSortAsync does, is a guard. The other
        // queries aggregate the points they read (a last() by series, which grows with the series in range) and spill
        // those aggregations past MetricSpillBytes (MetricGroupByLimit).
        var settings = new Dictionary<string, object> { ["max_bytes_before_external_sort"] = MetricSpillBytes };
        if (MetricGroupByLimit(aggregation))
        {
            settings["max_bytes_before_external_group_by"] = MetricSpillBytes;
        }

        AddTwoLevelAggregation(settings);
        var groups = aggregation.Query.GroupBy;
        var raw = await ReadSpillingSortAsync(statement.Sql, parameters, async reader =>
        {
            var rows = new List<MetricRawRow>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var keys = new object?[groups.Count];
                for (var i = 0; i < keys.Length; i++)
                {
                    keys[i] = reader.IsDBNull(i) ? null : groups[i].Type switch
                    {
                        ColumnType.Time => Utc(reader.GetValue(i)),
                        ColumnType.String => reader.GetString(i),
                        ColumnType.Number => Finite(Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture)),
                        _ => AggregateResult.JsonValue(reader.GetString(i)),
                    };
                }

                object? Raw(int offset) => keys.Length + offset < reader.FieldCount && !reader.IsDBNull(keys.Length + offset)
                    ? reader.GetValue(keys.Length + offset)
                    : null;
                rows.Add(new MetricRawRow(keys, Raw(0), Raw(1), Raw(2), Raw(3)));
            }

            return rows;
        }, settings, smallSortBlocks: true, cancellationToken, sending: MetricQuerySent);

        return MetricResults.Build(aggregation, statement.Shape, raw);
    }

    /// <summary>
    /// Time buckets a query of increases by time alone may have without the group-by limit: its range (from where it
    /// reads) over the bucket width, plus one at each end. Each holds a few numbers, so this many take a few MiB. Nothing
    /// else caps them: <c>time()</c> takes 1s to 366d, <c>Query:MaxRange</c> is unset by default, and the row limit comes
    /// after the aggregation.
    /// </summary>
    internal const double FewTimeBuckets = 100_000;

    // Whether a metric query's aggregations spill past MetricSpillBytes. Every query's do, but those of a rate, increase,
    // or histogram count, sum or avg not grouped at all, or grouped by time alone over a range with room for at most
    // FewTimeBuckets buckets: each group holds a few numbers, and ClickHouse compares an aggregation's limit with the whole
    // query's memory, which the windows' pipeline takes most of, so an aggregation of a few rows spilled hundreds of parts
    // and took twice as long, for no less memory (two million points, 32 MiB: 162.6 MiB and 1.1 s against 158.5 MiB and
    // 0.5 s without, #320). Over a wider or open range, time(1s) has room for any number of buckets (a year: 31 million),
    // so the limit stays. A histogram percentile sums each bucket's bucket counts as an array (and per bucket layout),
    // which can be large for every one of many time buckets, and a query grouped by an attribute or resource key has any
    // number of groups: both keep the limit. Near it, an aggregation of increases may spill early: slower, never wrong.
    internal static bool MetricGroupByLimit(MetricAggregation aggregation) =>
        !aggregation.Query.UsesIncreases(aggregation.Type)
        || aggregation.Query.Function == MetricFunction.Percentile
        || aggregation.Query.GroupBy.Any(g => g is not TimeBucket)
        || (aggregation.Query.GroupBy.OfType<TimeBucket>().FirstOrDefault() is { } bucket
            && !(aggregation.ReadFrom is { } from && aggregation.To is { } to && (to - from) / bucket.Width + 2 <= FewTimeBuckets));

    /// <summary>Rows and bytes on disk of the metric points table (active parts).</summary>
    public Task<(long Rows, long Bytes)> GetMetricUsageAsync(CancellationToken cancellationToken = default) => GetUsageAsync("metric_points", cancellationToken);
}
