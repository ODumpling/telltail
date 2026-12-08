using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Profiles;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Profiles: hot table `profile_samples` in hot.duckdb, sealed to `segments/profiles` (see DuckDbEventStore.Segments.cs).
// A row is one distinct stack of one profile for one sample type: frames as text, root first (Parquet's dictionary
// encoding stores each repeated frame once per row group), with a hash of the stack to merge by.
public sealed partial class DuckDbEventStore : IProfileStore, IProfileQuery
{
    // Columns in the shared logical profile samples schema order.
    private const string ProfileColumns =
        "timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels, resource, " +
        "profile_id, ingested_at, api_key_id";

    private const string ProfileSchema =
        """
        CREATE TABLE IF NOT EXISTS profile_samples (
            timestamp    TIMESTAMPTZ NOT NULL,
            end_time     TIMESTAMPTZ NOT NULL,
            service      VARCHAR,
            environment  VARCHAR,
            profile_type VARCHAR NOT NULL,
            unit         VARCHAR NOT NULL,
            stack_id     UBIGINT NOT NULL,
            stack        VARCHAR[] NOT NULL,
            stack_size   UINTEGER NOT NULL,
            value        BIGINT NOT NULL,
            trace_id     VARCHAR,
            span_id      VARCHAR,
            labels       VARCHAR NOT NULL,
            resource     MAP(VARCHAR, VARCHAR) NOT NULL,
            profile_id   VARCHAR NOT NULL,
            ingested_at  TIMESTAMPTZ NOT NULL,
            api_key_id   UINTEGER
        );
        """;

    // Same staging trick as events: the appender can't write MAP values.
    private const string ProfileStagingSchema =
        """
        CREATE TEMP TABLE IF NOT EXISTS profile_samples_staging (
            timestamp       TIMESTAMPTZ,
            end_time        TIMESTAMPTZ,
            service         VARCHAR,
            environment     VARCHAR,
            profile_type    VARCHAR,
            unit            VARCHAR,
            stack_id        UBIGINT,
            stack           VARCHAR[],
            stack_size      UINTEGER,
            value           BIGINT,
            trace_id        VARCHAR,
            span_id         VARCHAR,
            labels          VARCHAR,
            resource_keys   VARCHAR[],
            resource_values VARCHAR[],
            profile_id      VARCHAR,
            ingested_at     TIMESTAMPTZ,
            api_key_id      UINTEGER
        );
        """;

    private const string MoveStagedProfiles =
        $"""
        INSERT INTO profile_samples ({ProfileColumns})
        SELECT timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels,
               map(resource_keys, resource_values), profile_id, ingested_at, api_key_id
        FROM profile_samples_staging;
        DROP TABLE profile_samples_staging;
        """;

    private long _hotProfileRows;
    private long _hotProfileStackBytes;

    /// <summary>Approximate number of profile samples in the hot table (not yet sealed).</summary>
    public long ProfileHotRowCount => Interlocked.Read(ref _hotProfileRows);

    /// <summary>
    /// Approximate sum of the hot profile samples' <see cref="ProfileSample.StackSize"/>: what a seal of them sorts, besides
    /// their other columns.
    /// </summary>
    public long ProfileHotStackBytes => Interlocked.Read(ref _hotProfileStackBytes);

    public async Task AppendAsync(IReadOnlyList<ProfileSample> samples, CancellationToken cancellationToken = default)
    {
        if (samples.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, ProfileStagingSchema, cancellationToken);

        long stackBytes = 0;
        using (var appender = connection.CreateAppender("profile_samples_staging"))
        {
            foreach (var s in samples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var size = s.StackSize;
                stackBytes += size;
                appender.CreateRow()
                    .AppendValue(s.Timestamp)
                    .AppendValue(s.EndTime)
                    .AppendValue(s.Service)
                    .AppendValue(s.Environment)
                    .AppendValue(s.Type)
                    .AppendValue(s.Unit)
                    .AppendValue(s.StackId)
                    .AppendValue(s.Stack.ToList())
                    .AppendValue(size)
                    .AppendValue(s.Value)
                    .AppendValue(s.TraceId)
                    .AppendValue(s.SpanId)
                    .AppendValue(JsonSerializer.Serialize(s.Labels))
                    .AppendValue(s.Resource.Keys.ToList())
                    .AppendValue(s.Resource.Values.ToList())
                    .AppendValue(s.ProfileId)
                    .AppendValue(s.IngestedAt)
                    .AppendValue(s.ApiKeyId)
                    .EndRow();
            }
        }

        await ExecuteAsync(connection, MoveStagedProfiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Add(ref _hotProfileRows, samples.Count);
        Interlocked.Add(ref _hotProfileStackBytes, stackBytes);
    }

    /// <inheritdoc />
    /// <remarks>Hot samples plus the profile segments overlapping the range, in one snapshot.</remarks>
    public async Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var source = await ProfileSourceAsync(connection, "timestamp, service, profile_type, unit, value, profile_id", query.From, query.To, cancellationToken);
        var conditions = TimeConditions(query.From, query.To);

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT service, profile_type, unit, count(DISTINCT profile_id), {ClampedSum("sum(value)")}, max(timestamp) "
            + $"FROM ({source})"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + " GROUP BY service, profile_type, unit ORDER BY service NULLS LAST, profile_type, unit LIMIT $limit";
        command.Parameters.Add(new DuckDBParameter("limit", query.Limit));
        AddTimeParameters(command, query.From, query.To);

        var types = new List<ProfileTypeInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            types.Add(new ProfileTypeInfo(
                GetNullableString(reader, 0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return types;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Hot samples plus the profile segments overlapping the range from <see cref="ProfileFilter.ReadFrom"/> (profiles
    /// still running at its start), in one snapshot: the stacks and the total can't disagree.
    /// </remarks>
    public async Task<ProfileStacks> ReadStacksAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var source = await ProfileSourceAsync(connection, ProfileColumns, filter.ReadFrom, filter.To, cancellationToken);
        var where = ProfileConditions(filter, overlapping: true);

        // One pass over the light columns sums (stack_id, value) by stack, with each stack's stored size, the total and
        // the stack count over every group; p_read is the size read up to and including each top stack. Only the stacks
        // within maxSize have their frames read, by a second scan limited to their ids; the first stack past it comes
        // back without frames (for the total and count when no stack fits) and ends the read. Ties break on stack_id,
        // and the cut is the same stack in ClickHouse.
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH top AS MATERIALIZED (
                SELECT stack_id, p_sum, p_all, p_stacks, p_size,
                       sum(p_size) OVER (ORDER BY p_sum DESC, stack_id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS p_read
                FROM (
                    SELECT stack_id, p_sum, p_size, sum(p_sum) OVER () AS p_all, count(*) OVER () AS p_stacks
                    FROM (SELECT stack_id, sum(value) AS p_sum, max(stack_size) AS p_size FROM ({source}) WHERE {where} GROUP BY stack_id)
                    ORDER BY p_sum DESC, stack_id LIMIT $limit
                )
            )
            SELECT {ClampedSum("top.p_sum")}, {ClampedSum("top.p_all")}, top.p_stacks, frames.p_stack, CAST(top.p_read AS BIGINT)
            FROM top LEFT JOIN (
                SELECT stack_id, any_value(stack) AS p_stack FROM ({source})
                WHERE {where} AND stack_id IN (SELECT stack_id FROM top WHERE p_read <= $max_size) GROUP BY stack_id
            ) AS frames ON frames.stack_id = top.stack_id
            WHERE top.p_read - top.p_size <= $max_size
            ORDER BY top.p_sum DESC, top.stack_id
            """;
        AddProfileParameters(command, filter, overlapping: true);
        command.Parameters.Add(new DuckDBParameter("limit", Math.Max(1, maxStacks)));
        command.Parameters.Add(new DuckDBParameter("max_size", Math.Max(0, maxSize)));

        long total = 0, count = 0;
        var stacks = new List<StackValue>();
        var names = new FrameNames();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total = reader.GetInt64(1);
            count = reader.GetInt64(2);
            if (reader.GetInt64(4) > maxSize)
            {
                break; // the rest count in the root's self; ClickHouse stops at the same stack
            }

            stacks.Add(new StackValue(names.Share(reader.GetFieldValue<List<string>>(3)), reader.GetInt64(0)));
        }

        return new ProfileStacks(stacks, total, count);
    }

    public async Task<IReadOnlyList<ProfilePoint>> ReadSeriesAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var source = await ProfileSourceAsync(connection, ProfileColumns, filter.From, filter.To, cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {DuckDbDialect.Instance.TimeBucket("timestamp", "$step")} AS p_time, {ClampedSum("sum(value)")} "
            + $"FROM ({source}) WHERE {ProfileConditions(filter, overlapping: false)} GROUP BY p_time ORDER BY p_time";
        AddProfileParameters(command, filter, overlapping: false);
        command.Parameters.Add(new DuckDBParameter("step", (long)step.TotalMilliseconds));

        var points = new List<ProfilePoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            points.Add(new ProfilePoint(reader.GetFieldValue<DateTimeOffset>(0), reader.GetInt64(1)));
        }

        return points;
    }

    /// <summary>All cataloged profile segments, newest data first.</summary>
    public async Task<IReadOnlyList<SegmentInfo>> ListProfileSegmentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
    }

    /// <summary>
    /// <see cref="SealAsync(CancellationToken)"/> for profile samples: <c>segments/profiles/yyyy/MM/dd/seg-&lt;uuidv7&gt;.parquet</c>,
    /// sorted by service, type, unit, time; cataloged in <c>profile_segments</c>.
    /// </summary>
    public Task<SegmentInfo?> SealProfilesAsync(CancellationToken cancellationToken = default) => SealAsync(ProfileSignal, cancellationToken);

    /// <summary>When the oldest profile sample still in hot was ingested, or <c>null</c> when none is.</summary>
    public Task<DateTimeOffset?> GetOldestHotProfileIngestedAtAsync(CancellationToken cancellationToken = default) =>
        GetOldestHotIngestedAtAsync(ProfileSignal, cancellationToken);

    // The hot samples and every profile segment overlapping the range, as one relation of the given columns.
    private async Task<string> ProfileSourceAsync(
        DuckDBConnection connection, string columns, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken)
    {
        var segments = await FetchAsync(await ListSegmentsToSearchAsync(connection, new EventSearch { From = from, To = to }, cancellationToken, ProfileSignal.Catalog), cancellationToken);
        return segments.Count == 0
            ? $"SELECT {columns} FROM profile_samples"
            : $"SELECT {columns} FROM profile_samples UNION ALL SELECT {columns} FROM read_parquet([{string.Join(", ", segments.Select(s => Literal(FullPath(s.Path))))}])";
    }

    /// <summary>
    /// The filter as a condition. Overlapping (flame graphs): profiles starting from <see cref="ProfileFilter.ReadFrom"/>
    /// that start in the range or end after its start; else (series) those starting in the range.
    /// </summary>
    private static string ProfileConditions(ProfileFilter filter, bool overlapping)
    {
        var conditions = new List<string> { "profile_type = $type", "unit = $unit" };
        if (filter.From is not null)
        {
            conditions.Add(overlapping ? "timestamp >= $read_from AND (timestamp >= $from OR end_time > $from)" : "timestamp >= $from");
        }

        if (filter.To is not null)
        {
            conditions.Add("timestamp < $to");
        }

        if (filter.Service is not null)
        {
            conditions.Add("service = $service");
        }

        // A span id alone picks the span: some integrations label samples with span_id only.
        if (filter.SpanId is not null)
        {
            conditions.Add("span_id = $span_id");
        }
        else if (filter.TraceId is not null)
        {
            conditions.Add("trace_id = $trace_id");
        }

        return string.Join(" AND ", conditions);
    }

    // A sum (HUGEINT for BIGINT values: it can't overflow) clamped to ±2^53, as ClickHouse's: totals stay exact in JSON.
    private static string ClampedSum(string sum) =>
        $"CAST(greatest(least(coalesce({sum}, 0), {ProfileSample.MaxValue}), -{ProfileSample.MaxValue}) AS BIGINT)";

    private static void AddProfileParameters(DuckDBCommand command, ProfileFilter filter, bool overlapping)
    {
        command.Parameters.Add(new DuckDBParameter("type", filter.Type));
        command.Parameters.Add(new DuckDBParameter("unit", filter.Unit));
        AddTimeParameters(command, filter.From, filter.To);
        if (overlapping && filter.ReadFrom is { } readFrom)
        {
            command.Parameters.Add(new DuckDBParameter("read_from", readFrom));
        }

        if (filter.Service is not null)
        {
            command.Parameters.Add(new DuckDBParameter("service", filter.Service));
        }

        if (filter.SpanId is not null)
        {
            command.Parameters.Add(new DuckDBParameter("span_id", filter.SpanId));
        }
        else if (filter.TraceId is not null)
        {
            command.Parameters.Add(new DuckDBParameter("trace_id", filter.TraceId));
        }
    }
}
