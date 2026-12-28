using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Metrics: hot table `metric_points` in hot.duckdb, sealed to `segments/metrics` (see DuckDbEventStore.Segments.cs).
public sealed partial class DuckDbEventStore : IMetricStore, IMetricQuery
{
    // Columns in the shared logical metric points schema order.
    private const string MetricColumns =
        "timestamp, start_time, name, description, unit, type, temporality, monotonic, series_id, value, " +
        "hist_count, hist_sum, hist_min, hist_max, bounds, bucket_counts, service, environment, attributes, resource, " +
        "scope_name, scope_version, ingested_at, api_key_id";

    private const string MetricSchema =
        """
        CREATE TABLE IF NOT EXISTS metric_points (
            timestamp     TIMESTAMPTZ NOT NULL,
            start_time    TIMESTAMPTZ NOT NULL,
            name          VARCHAR NOT NULL,
            description   VARCHAR,
            unit          VARCHAR,
            type          VARCHAR NOT NULL,
            temporality   VARCHAR NOT NULL,
            monotonic     BOOLEAN NOT NULL,
            series_id     UBIGINT NOT NULL,
            value         DOUBLE,
            hist_count    BIGINT,
            hist_sum      DOUBLE,
            hist_min      DOUBLE,
            hist_max      DOUBLE,
            bounds        DOUBLE[] NOT NULL,
            bucket_counts BIGINT[] NOT NULL,
            service       VARCHAR,
            environment   VARCHAR,
            attributes    JSON NOT NULL,
            resource      MAP(VARCHAR, VARCHAR) NOT NULL,
            scope_name    VARCHAR,
            scope_version VARCHAR,
            ingested_at   TIMESTAMPTZ NOT NULL,
            api_key_id    UINTEGER
        );
        """;

    // Same staging trick as events: the appender can't write MAP values.
    private const string MetricStagingSchema =
        """
        CREATE TEMP TABLE IF NOT EXISTS metric_points_staging (
            timestamp       TIMESTAMPTZ,
            start_time      TIMESTAMPTZ,
            name            VARCHAR,
            description     VARCHAR,
            unit            VARCHAR,
            type            VARCHAR,
            temporality     VARCHAR,
            monotonic       BOOLEAN,
            series_id       UBIGINT,
            value           DOUBLE,
            hist_count      BIGINT,
            hist_sum        DOUBLE,
            hist_min        DOUBLE,
            hist_max        DOUBLE,
            bounds          DOUBLE[],
            bucket_counts   BIGINT[],
            service         VARCHAR,
            environment     VARCHAR,
            attributes      VARCHAR,
            resource_keys   VARCHAR[],
            resource_values VARCHAR[],
            scope_name      VARCHAR,
            scope_version   VARCHAR,
            ingested_at     TIMESTAMPTZ,
            api_key_id      UINTEGER
        );
        """;

    private const string MoveStagedMetrics =
        $"""
        INSERT INTO metric_points ({MetricColumns})
        SELECT timestamp, start_time, name, description, unit, type, temporality, monotonic, series_id, value,
               hist_count, hist_sum, hist_min, hist_max, bounds, bucket_counts, service, environment, attributes,
               map(resource_keys, resource_values), scope_name, scope_version, ingested_at, api_key_id
        FROM metric_points_staging;
        DROP TABLE metric_points_staging;
        """;

    private long _hotMetricRows;

    /// <summary>Approximate number of metric data points in the hot table (not yet sealed).</summary>
    public long MetricHotRowCount => Interlocked.Read(ref _hotMetricRows);

    public async Task AppendAsync(IReadOnlyList<MetricPoint> points, CancellationToken cancellationToken = default)
    {
        if (points.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, MetricStagingSchema, cancellationToken);

        using (var appender = connection.CreateAppender("metric_points_staging"))
        {
            foreach (var p in points)
            {
                cancellationToken.ThrowIfCancellationRequested();
                appender.CreateRow()
                    .AppendValue(p.Timestamp)
                    .AppendValue(p.StartTime)
                    .AppendValue(p.Name)
                    .AppendValue(p.Description)
                    .AppendValue(p.Unit)
                    .AppendValue(p.Type.ToString())
                    .AppendValue(p.Temporality)
                    .AppendValue(p.Monotonic)
                    .AppendValue(p.SeriesId)
                    .AppendValue(p.Value)
                    .AppendValue(p.Count)
                    .AppendValue(p.Sum)
                    .AppendValue(p.Min)
                    .AppendValue(p.Max)
                    .AppendValue(p.Bounds.ToList())
                    .AppendValue(p.BucketCounts.ToList())
                    .AppendValue(p.Service)
                    .AppendValue(p.Environment)
                    .AppendValue(JsonSerializer.Serialize(p.Attributes))
                    .AppendValue(p.Resource.Keys.ToList())
                    .AppendValue(p.Resource.Values.ToList())
                    .AppendValue(p.ScopeName)
                    .AppendValue(p.ScopeVersion)
                    .AppendValue(p.IngestedAt)
                    .AppendValue(p.ApiKeyId)
                    .EndRow();
            }
        }

        await ExecuteAsync(connection, MoveStagedMetrics, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Add(ref _hotMetricRows, points.Count);
    }

    /// <inheritdoc />
    /// <remarks>Hot points plus the metric segments overlapping the range, in one snapshot.</remarks>
    public Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListMetricsOnceAsync(query, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<MetricInfo>> ListMetricsOnceAsync(MetricListQuery query, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var source = await MetricSourceAsync(
            connection, "name, type, unit, description, temporality, monotonic, timestamp" + MetricScopeColumns(query.Scope), query.From, query.To, cancellationToken);

        await using var command = connection.CreateCommand();
        var conditions = TimeConditions(query.From, query.To);
        if (query.Name is not null)
        {
            conditions.Add("name = $name");
        }

        conditions.AddRange(MetricScope(command, query.Scope));
        command.CommandText =
            $"SELECT name, type, max(unit), max(description), arg_max(temporality, timestamp), arg_max(monotonic, timestamp), count(*), max(timestamp) FROM ({source})"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + " GROUP BY name, type ORDER BY name, type LIMIT $limit";
        command.Parameters.Add(new DuckDBParameter("limit", query.Limit));
        AddTimeParameters(command, query.From, query.To);
        if (query.Name is not null)
        {
            command.Parameters.Add(new DuckDBParameter("name", query.Name));
        }

        var metrics = new List<MetricInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            metrics.Add(new MetricInfo(
                reader.GetString(0),
                Enum.Parse<MetricType>(reader.GetString(1)),
                GetNullableString(reader, 2),
                GetNullableString(reader, 3),
                reader.GetString(4),
                reader.GetBoolean(5),
                reader.GetInt64(6),
                reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return metrics;
    }

    public Task<MetricAttributes> ListMetricAttributesAsync(MetricAttributeQuery query, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListMetricAttributesOnceAsync(query, cancellationToken), cancellationToken);

    private async Task<MetricAttributes> ListMetricAttributesOnceAsync(MetricAttributeQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (name, from, to) = (query.Name, query.From, query.To);
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var source = await MetricSourceAsync(
            connection, "name, timestamp, attributes, resource" + (query.Scope is null ? "" : ", service, environment, start_time, type, temporality"), from, to, cancellationToken);
        await using var command = connection.CreateCommand();
        var conditions = TimeConditions(from, to);
        conditions.Add("name = $name");
        conditions.AddRange(MetricScope(command, query.Scope));
        command.CommandText =
            $"SELECT CAST(attributes AS VARCHAR), map_keys(resource) FROM ({source}) WHERE {string.Join(" AND ", conditions)} ORDER BY timestamp DESC LIMIT $limit";
        command.Parameters.Add(new DuckDBParameter("name", name));
        command.Parameters.Add(new DuckDBParameter("limit", MetricAttributes.SampleSize));
        AddTimeParameters(command, from, to);

        var attributes = new List<IEnumerable<string>>();
        var resource = new List<IEnumerable<string>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            attributes.Add(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.GetString(0))!.Keys);
            resource.Add(reader.GetFieldValue<List<string>>(1));
        }

        return MetricAttributes.From(attributes, resource);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Hot points plus the metric segments overlapping the range (from <see cref="MetricAggregation.ReadFrom"/>, so a
    /// cumulative series' baseline is read), in one snapshot (a seal can't hide or double rows).
    /// </remarks>
    public Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => QueryMetricOnceAsync(aggregation, cancellationToken), cancellationToken);

    private async Task<AggregateResult> QueryMetricOnceAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var readFrom = aggregation.ReadFrom;
        var source = await MetricSourceAsync(connection, MetricColumns, readFrom, aggregation.To, cancellationToken);

        var start = aggregation.From is null
            ? null
            : new MetricRangeStart("timestamp >= $from", readFrom != aggregation.From ? "timestamp >= $baseline" : null, readFrom);
        var statement = SqlTranslator.TranslateMetric(
            aggregation.Query, aggregation.Type, DuckDbDialect.Instance, $"({source})", TimeConditions(null, aggregation.To), "$limit",
            now: aggregation.Now ?? DateTimeOffset.UtcNow, start: start);

        await using var command = connection.CreateCommand();
        command.CommandText = statement.Sql;
        command.Parameters.Add(new DuckDBParameter("limit", aggregation.RowsToRead));
        AddTimeParameters(command, aggregation.From, aggregation.To);
        if (start?.Baseline is not null)
        {
            command.Parameters.Add(new DuckDBParameter("baseline", readFrom!.Value));
        }

        foreach (var parameter in statement.Parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        var groups = aggregation.Query.GroupBy;
        var raw = new List<MetricRawRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var keys = new object?[groups.Count];
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i] = reader.IsDBNull(i) ? null : groups[i].Type switch
                {
                    ColumnType.Time => reader.GetFieldValue<DateTimeOffset>(i),
                    ColumnType.String => reader.GetString(i),
                    ColumnType.Number => Finite(Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture)),
                    _ => AggregateResult.JsonValue(reader.GetString(i)),
                };
            }

            object? Raw(int offset) => keys.Length + offset < reader.FieldCount && !reader.IsDBNull(keys.Length + offset)
                ? reader.GetValue(keys.Length + offset)
                : null;
            raw.Add(new MetricRawRow(keys, Raw(0), Raw(1), Raw(2), Raw(3)));
        }

        return MetricResults.Build(aggregation, statement.Shape, raw);
    }

    /// <summary>All cataloged metric segments, newest data first.</summary>
    public Task<IReadOnlyList<SegmentInfo>> ListMetricSegmentsAsync(CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListMetricSegmentsOnceAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<SegmentInfo>> ListMetricSegmentsOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadSegmentsAsync(connection, MetricSignal, id: null, cancellationToken);
    }

    /// <summary>
    /// <see cref="SealAsync(CancellationToken)"/> for metric data points: <c>segments/metrics/yyyy/MM/dd/seg-&lt;uuidv7&gt;.parquet</c>,
    /// sorted by name, series, time; cataloged in <c>metric_segments</c>.
    /// </summary>
    public Task<SegmentInfo?> SealMetricsAsync(CancellationToken cancellationToken = default) => SealAsync(MetricSignal, cancellationToken);

    /// <summary>When the oldest metric data point still in hot was ingested, or <c>null</c> when none is.</summary>
    public Task<DateTimeOffset?> GetOldestHotMetricIngestedAtAsync(CancellationToken cancellationToken = default) =>
        GetOldestHotIngestedAtAsync(MetricSignal, cancellationToken);

    // The hot points and every metric segment overlapping the range, as one relation of the given columns.
    private async Task<string> MetricSourceAsync(
        DuckDBConnection connection, string columns, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken)
    {
        var segments = await FetchAsync(await ListSegmentsToSearchAsync(connection, new EventSearch { From = from, To = to }, cancellationToken, MetricSignal.Catalog), cancellationToken);
        return segments.Count == 0
            ? $"SELECT {columns} FROM metric_points"
            : $"SELECT {columns} FROM metric_points UNION ALL SELECT {columns} FROM read_parquet([{string.Join(", ", segments.Select(s => Literal(FullPath(s.Path))))}])";
    }

    // A read's scope (MetricListQuery.Scope, MetricAttributeQuery.Scope: a caller's access scope) on the points read, its
    // parameters added to the command.
    private static IEnumerable<string> MetricScope(DuckDBCommand command, Predicate? scope)
    {
        if (scope is null)
        {
            return [];
        }

        var translated = SqlTranslator.Translate(scope, DuckDbDialect.Instance, "scope", TqlTarget.Metrics);
        foreach (var parameter in translated.Parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        return [$"({translated.Sql})"];
    }

    // The columns a scope may read besides those a list reads: service, environment, attributes and resource, and a time
    // condition's start time (WholeInterval, #433: with the type, temporality and timestamp a list reads already).
    private static string MetricScopeColumns(Predicate? scope) => scope is null ? "" : ", service, environment, attributes, resource, start_time";

    private static List<string> TimeConditions(DateTimeOffset? from, DateTimeOffset? to)
    {
        var conditions = new List<string>(2);
        if (from is not null)
        {
            conditions.Add("timestamp >= $from");
        }

        if (to is not null)
        {
            conditions.Add("timestamp < $to");
        }

        return conditions;
    }
}
