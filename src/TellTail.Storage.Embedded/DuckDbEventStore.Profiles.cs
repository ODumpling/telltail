using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Profiles;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Profiles: hot table `profile_samples` in hot.duckdb, sealed to `segments/profiles` (see DuckDbEventStore.Segments.cs).
// A row is one distinct stack of one profile for one sample type, with a hash of the stack to merge by. The stack is a
// list of frame ids, root first (ProfileSample.FrameId: a hash of the name, the same everywhere); the names are kept
// apart, once per id: in the hot table `profile_frames` (each append adds its batch's, so ids may repeat there) and, for
// each segment, in its frames file (`seg-<id>.frames`, SegmentInfo.Frames). A flame graph picks its stacks from the
// light columns, reads only those stacks' id lists, then looks up only their names (#280): no scan holds a chunk of
// rows' whole frame names. Segments written before (SegmentInfo.FrameIdsFormat) hold the names in their stacks; reads
// take them from there, and compaction rewrites them with ids.
public sealed partial class DuckDbEventStore : IProfileStore, IProfileQuery
{
    // Columns in the shared logical profile samples schema order.
    private const string ProfileColumns =
        "timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels, resource, " +
        "profile_id, ingested_at, api_key_id";

    // What a flame graph's filter and stack picking read (ProfileConditions), and its stacks.
    private static readonly string[] ProfileStackColumns =
        ["timestamp", "end_time", "service", "profile_type", "unit", "stack_id", "stack", "stack_size", "value", "trace_id", "span_id"];

    // A caller's scope (AccessScope.ResourceFilter) reads only these, which profile samples have as events do: translated
    // for events, it reads them by the same names.
    private static SqlFilter? ProfileScope(Predicate? scope) =>
        scope is null ? null : SqlTranslator.Translate(scope, DuckDbDialect.Instance, "scope");

    // The columns a read takes, with those its scope reads (a ResourceFilter: the timestamp, which every read takes, the
    // service, the environment and the resource map), so a scope on the service doesn't read every sample's resource map.
    private static IReadOnlyList<string> ProfileColumnsRead(IReadOnlyList<string> columns, Predicate? scope)
    {
        if (scope is null)
        {
            return columns;
        }

        var reads = scope.Properties().Select(r => r.Property).ToList();
        return
        [
            .. columns
                .Union(["timestamp"])
                .Union(reads.Any(p => p is BuiltInProperty { Field: BuiltIn.Service }) ? ["service"] : [])
                .Union(reads.Any(p => p is BuiltInProperty { Field: BuiltIn.Environment }) ? ["environment"] : [])
                .Union(reads.Any(p => p is ResourceProperty) ? ["resource"] : []),
        ];
    }

    // conditions (joined by AND), then the scope's; its parameters added to command.
    private static string ProfileWhere(DuckDBCommand command, string conditions, SqlFilter? scope)
    {
        if (scope is null)
        {
            return conditions;
        }

        foreach (var parameter in scope.Parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        return conditions.Length == 0 ? $"({scope.Sql})" : $"{conditions} AND ({scope.Sql})";
    }

    private static readonly string ProfileSchema = ProfileTableSql("profile_samples") +
        """
        CREATE TABLE IF NOT EXISTS profile_frames (
            frame_id UBIGINT NOT NULL,
            name     VARCHAR NOT NULL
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
            stack           UBIGINT[],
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
        CREATE TEMP TABLE IF NOT EXISTS profile_frames_staging (
            frame_id UBIGINT,
            name     VARCHAR
        );
        """;

    private const string MoveStagedProfiles =
        $"""
        INSERT INTO profile_samples ({ProfileColumns})
        SELECT timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels,
               map(resource_keys, resource_values), profile_id, ingested_at, api_key_id
        FROM profile_samples_staging;
        INSERT INTO profile_frames SELECT frame_id, name FROM profile_frames_staging;
        DROP TABLE profile_samples_staging;
        DROP TABLE profile_frames_staging;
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
        var frameIds = new Dictionary<string, ulong>(StringComparer.Ordinal);
        using (var appender = connection.CreateAppender("profile_samples_staging"))
        {
            foreach (var s in samples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var size = s.StackSize;
                stackBytes += size;
                var stack = new List<ulong>(s.Stack.Count);
                foreach (var frame in s.Stack)
                {
                    if (!frameIds.TryGetValue(frame, out var frameId))
                    {
                        frameIds[frame] = frameId = ProfileSample.FrameId(frame);
                    }

                    stack.Add(frameId);
                }

                appender.CreateRow()
                    .AppendValue(s.Timestamp)
                    .AppendValue(s.EndTime)
                    .AppendValue(s.Service)
                    .AppendValue(s.Environment)
                    .AppendValue(s.Type)
                    .AppendValue(s.Unit)
                    .AppendValue(s.StackId)
                    .AppendValue(stack)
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

        // The batch's frame names, once each: a seal takes the names of the rows it moves from here (same snapshot).
        using (var appender = connection.CreateAppender("profile_frames_staging"))
        {
            foreach (var (name, frameId) in frameIds)
            {
                appender.CreateRow().AppendValue(frameId).AppendValue(name).EndRow();
            }
        }

        await ExecuteAsync(connection, MoveStagedProfiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Add(ref _hotProfileRows, samples.Count);
        Interlocked.Add(ref _hotProfileStackBytes, stackBytes);
    }

    /// <inheritdoc />
    /// <remarks>Hot samples plus the profile segments overlapping the range, in one snapshot.</remarks>
    public Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListProfileTypesOnceAsync(query, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesOnceAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var scope = ProfileScope(query.Scope);
        var source = await ProfileSourceAsync(
            connection, ProfileColumnsRead(["timestamp", "service", "profile_type", "unit", "value", "profile_id"], query.Scope), query.From, query.To, cancellationToken);

        await using var command = connection.CreateCommand();
        var where = ProfileWhere(command, string.Join(" AND ", TimeConditions(query.From, query.To)), scope);
        command.CommandText =
            $"SELECT service, profile_type, unit, count(DISTINCT profile_id), {ClampedSum("sum(value)")}, max(timestamp) "
            + $"FROM ({source.Rows})"
            + (where.Length == 0 ? "" : " WHERE " + where)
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
    /// still running at its start), in one snapshot: the stacks, their names and the total can't disagree.
    /// </remarks>
    public Task<ProfileStacks> ReadStacksAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ReadStacksOnceAsync(filter, maxStacks, maxSize, cancellationToken), cancellationToken);

    private async Task<ProfileStacks> ReadStacksOnceAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var scope = ProfileScope(filter.Scope);
        var source = await ProfileSourceAsync(connection, ProfileColumnsRead(ProfileStackColumns, filter.Scope), filter.ReadFrom, filter.To, cancellationToken);

        // One pass over the light columns sums (stack_id, value) by stack, with each stack's stored size, the total and
        // the stack count over every group; p_read is the size read up to and including each top stack. Only the stacks
        // within maxSize have their frames read, by a second scan limited to their ids: lists of frame ids (or of names,
        // in segments written before frame ids); the first stack past it comes back without frames (for the total and
        // count when no stack fits) and ends the read. Ties break on stack_id, and the cut is the same stack in ClickHouse.
        await using var command = connection.CreateCommand();
        var where = ProfileWhere(command, ProfileConditions(filter, overlapping: true), scope);
        command.CommandText =
            $"""
            WITH top AS MATERIALIZED (
                SELECT stack_id, p_sum, p_all, p_stacks, p_size,
                       sum(p_size) OVER (ORDER BY p_sum DESC, stack_id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS p_read
                FROM (
                    SELECT stack_id, p_sum, p_size, sum(p_sum) OVER () AS p_all, count(*) OVER () AS p_stacks
                    FROM (SELECT stack_id, sum(value) AS p_sum, max(stack_size) AS p_size FROM ({source.Rows}) WHERE {where} GROUP BY stack_id)
                    ORDER BY p_sum DESC, stack_id LIMIT $limit
                )
            )
            SELECT {ClampedSum("top.p_sum")}, {ClampedSum("top.p_all")}, top.p_stacks, frames.p_stack, CAST(top.p_read AS BIGINT), frames.p_names
            FROM top LEFT JOIN (
                SELECT stack_id, any_value(stack) AS p_stack, any_value(stack_names) AS p_names FROM ({source.Rows})
                WHERE {where} AND stack_id IN (SELECT stack_id FROM top WHERE p_read <= $max_size) GROUP BY stack_id
            ) AS frames ON frames.stack_id = top.stack_id
            WHERE top.p_read - top.p_size <= $max_size
            ORDER BY top.p_sum DESC, top.stack_id
            """;
        AddProfileParameters(command, filter, overlapping: true);
        command.Parameters.Add(new DuckDBParameter("limit", Math.Max(1, maxStacks)));
        command.Parameters.Add(new DuckDBParameter("max_size", Math.Max(0, maxSize)));

        long total = 0, count = 0;
        var picked = new List<(List<ulong>? Ids, string[]? Names, long Value)>();
        var ids = new HashSet<ulong>();
        var names = new FrameNames();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                total = reader.GetInt64(1);
                count = reader.GetInt64(2);
                if (reader.GetInt64(4) > maxSize)
                {
                    break; // the rest count in the root's self; ClickHouse stops at the same stack
                }

                if (!reader.IsDBNull(5))
                {
                    picked.Add((null, names.Share(reader.GetFieldValue<List<string>>(5)), reader.GetInt64(0)));
                    continue;
                }

                var stack = reader.IsDBNull(3) ? [] : reader.GetFieldValue<List<ulong>>(3);
                ids.UnionWith(stack);
                picked.Add((stack, null, reader.GetInt64(0)));
            }
        }

        var byId = ids.Count == 0 ? [] : await ReadFrameNamesAsync(connection, source.Frames!, ids, names, cancellationToken);
        if (ids.Count > byId.Count)
        {
            // Never expected (every append and rewrite writes the names of its frames): shown, and reported once per read.
            var unknown = ids.Where(id => !byId.ContainsKey(id)).ToList();
            UnknownFrames?.Invoke(unknown.Count, unknown[0]);
        }

        var stacks = picked.Select(p => new StackValue(
            p.Names ?? [.. p.Ids!.Select(id => byId.TryGetValue(id, out var name) ? name : names.Share(UnknownFrameName(id)))],
            p.Value)).ToList();
        return new ProfileStacks(stacks, total, count);
    }

    /// <summary>
    /// Called once by a stacks read that found frame ids with no name in the hot table or the segments' frames files
    /// (shown as <c>&lt;unknown frame …&gt;</c>), with how many and one of them. Never expected: a segment's frames file
    /// deleted, or rewritten without some names, by hand (one that can't be read fails the read). The server logs a warning.
    /// </summary>
    public Action<int, ulong>? UnknownFrames { get; set; }

    /// <summary>
    /// The names the hot table holds of <paramref name="ids"/> (those it has): for the event migration, which looks there
    /// for names a profile segment's lost frames file held (<see cref="LostFrameNames"/>).
    /// </summary>
    public async Task<IReadOnlyDictionary<ulong, string>> ReadHotFrameNamesAsync(IReadOnlyCollection<ulong> ids, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadFrameNamesAsync(connection, $"SELECT frame_id, name FROM {ProfileSignal.FramesTable}", ids, new FrameNames(), cancellationToken);
    }

    // The names of frames ids from frames (hot table and segments' frames files, in the read's snapshot), shared.
    private static async Task<Dictionary<ulong, string>> ReadFrameNamesAsync(
        DuckDBConnection connection, string frames, IReadOnlyCollection<ulong> ids, FrameNames names, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT frame_id, any_value(name) FROM ({frames}) WHERE frame_id IN (SELECT unnest($ids)) GROUP BY frame_id";
        command.Parameters.Add(new DuckDBParameter("ids", ids.ToList()));
        var byId = new Dictionary<ulong, string>(ids.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            byId[reader.GetFieldValue<ulong>(0)] = names.Share(reader.GetString(1));
        }

        return byId;
    }

    public Task<IReadOnlyList<ProfilePoint>> ReadSeriesAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ReadSeriesOnceAsync(filter, step, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ProfilePoint>> ReadSeriesOnceAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var scope = ProfileScope(filter.Scope);
        var source = await ProfileSourceAsync(
            connection, ProfileColumnsRead(["timestamp", "end_time", "service", "profile_type", "unit", "value", "trace_id", "span_id"], filter.Scope), filter.From, filter.To,
            cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {DuckDbDialect.Instance.TimeBucket("timestamp", "$step")} AS p_time, {ClampedSum("sum(value)")} "
            + $"FROM ({source.Rows}) WHERE {ProfileWhere(command, ProfileConditions(filter, overlapping: false), scope)} GROUP BY p_time ORDER BY p_time";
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
    public Task<IReadOnlyList<SegmentInfo>> ListProfileSegmentsAsync(CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListProfileSegmentsOnceAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<SegmentInfo>> ListProfileSegmentsOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
    }

    /// <summary>
    /// <see cref="SealAsync(CancellationToken)"/> for profile samples: <c>segments/profiles/yyyy/MM/dd/seg-&lt;uuidv7&gt;.parquet</c>,
    /// sorted by service, type, unit, time and stack id, with its frame names in <c>seg-&lt;uuidv7&gt;.frames</c>; cataloged in <c>profile_segments</c>.
    /// </summary>
    public Task<SegmentInfo?> SealProfilesAsync(CancellationToken cancellationToken = default) => SealAsync(ProfileSignal, cancellationToken);

    /// <summary>When the oldest profile sample still in hot was ingested, or <c>null</c> when none is.</summary>
    public Task<DateTimeOffset?> GetOldestHotProfileIngestedAtAsync(CancellationToken cancellationToken = default) =>
        GetOldestHotIngestedAtAsync(ProfileSignal, cancellationToken);

    /// <summary>The hot profile samples table, named <paramref name="table"/>.</summary>
    private static string ProfileTableSql(string table) =>
        $"""
        CREATE TABLE IF NOT EXISTS {table} (
            timestamp    TIMESTAMPTZ NOT NULL,
            end_time     TIMESTAMPTZ NOT NULL,
            service      VARCHAR,
            environment  VARCHAR,
            profile_type VARCHAR NOT NULL,
            unit         VARCHAR NOT NULL,
            stack_id     UBIGINT NOT NULL,
            stack        UBIGINT[] NOT NULL,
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

    /// <summary>
    /// On open: a hot table written before frame ids (its stacks lists of names) becomes one of frame ids, its names moved
    /// to <c>profile_frames</c>, in one transaction (the table is copied, not altered: DuckDB replays an ALTER's expression
    /// from the WAL badly, see CatalogSchema), then checkpointed.
    /// </summary>
    /// <returns>The rows converted; <c>null</c> when the table already holds frame ids.</returns>
    private static long? UpgradeHotProfileStacks(DuckDBConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT data_type FROM duckdb_columns() WHERE schema_name = 'main' AND table_name = 'profile_samples' AND column_name = 'stack' AND database_name = current_database()";
        if (command.ExecuteScalar() is not "VARCHAR[]")
        {
            return null;
        }

        command.CommandText = "SELECT count(*) FROM profile_samples";
        var rows = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);

        command.CommandText =
            $"""
            BEGIN TRANSACTION;
            INSERT INTO profile_frames (frame_id, name) SELECT DISTINCT {FrameIdSql("name")}, name FROM (SELECT unnest(stack) AS name FROM profile_samples);
            DROP TABLE IF EXISTS profile_samples_upgrade;
            {ProfileTableSql("profile_samples_upgrade")}
            INSERT INTO profile_samples_upgrade BY NAME
            SELECT * REPLACE (list_transform(stack, lambda n: {FrameIdSql("n")}) AS stack) FROM profile_samples;
            DROP TABLE profile_samples;
            ALTER TABLE profile_samples_upgrade RENAME TO profile_samples;
            COMMIT;
            CHECKPOINT;
            """;
        command.ExecuteNonQuery();
        return rows;
    }

    /// <summary>
    /// The hot samples and every profile segment overlapping the range: their rows as one relation of
    /// <paramref name="columns"/> (with <c>stack</c>, also <c>stack_names</c>: segments written before frame ids give
    /// their stacks there, names, and a NULL <c>stack</c>; the others the reverse) and, with <c>stack</c>, the names of
    /// their frames (<c>frame_id</c>, <c>name</c>; ids may repeat; <c>null</c> without).
    /// </summary>
    private async Task<(string Rows, string? Frames)> ProfileSourceAsync(
        DuckDBConnection connection, IReadOnlyList<string> columns, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken)
    {
        var segments = await FetchAsync(await ListSegmentsToSearchAsync(connection, new EventSearch { From = from, To = to }, cancellationToken, ProfileSignal.Catalog), cancellationToken);
        var stacks = columns.Contains("stack");
        var plain = string.Join(", ", columns);
        var current = stacks ? plain + ", NULL::VARCHAR[] AS stack_names" : plain;
        var older = stacks ? string.Join(", ", columns.Select(c => c == "stack" ? "NULL::UBIGINT[] AS stack" : c)) + ", stack AS stack_names" : plain;
        var rows = new List<string> { $"SELECT {current} FROM profile_samples" };
        var frames = new List<string> { "SELECT frame_id, name FROM profile_frames" };
        foreach (var group in segments.GroupBy(s => s.Format >= SegmentInfo.FrameIdsFormat))
        {
            var files = string.Join(", ", group.Select(s => Literal(s.Path)));
            rows.Add($"SELECT {(group.Key ? current : older)} FROM read_parquet([{files}])");
            // A frames file gone (deleted by hand: the reaper deletes one only with its segment's catalog row, and not while
            // this query, registered, may read it) is left out rather than fail the read (DuckDB fails on a missing file):
            // its frames show as unknown, and are reported (UnknownFrames).
            var framesFiles = stacks && group.Key
                ? group.Select(s => FullPath(s.Frames ?? throw new InvalidOperationException($"The profile segment {s.Path} has no frames file."))).Where(File.Exists).ToList()
                : [];
            if (framesFiles.Count > 0)
            {
                frames.Add($"SELECT frame_id, name FROM read_parquet([{string.Join(", ", framesFiles.Select(Literal))}])");
            }
        }

        return (string.Join(" UNION ALL ", rows), stacks ? string.Join(" UNION ALL ", frames) : null);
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
