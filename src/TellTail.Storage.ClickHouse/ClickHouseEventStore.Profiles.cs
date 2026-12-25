using System.Globalization;
using System.Text.Json;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Profiles;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

// Profiles: the `profile_samples` table (daily partitions, sorted by type, unit, service, time; see ClickHouseSchema).
public sealed partial class ClickHouseEventStore : IProfileStore, IProfileQuery
{
    private const string ProfileColumns =
        "timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels, resource, " +
        "profile_id, ingested_at, api_key_id";

    private static readonly string[] ProfileColumnNames = ProfileColumns.Split(", ");

    /// <summary>
    /// Past this many bytes, a flame graph's aggregations by stack spill to disk rather than hold a row per stack in
    /// memory (#320). Settable so tests run the spilling paths on a few stacks.
    /// </summary>
    internal long ProfileSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// Tests: called with each flame graph query's id and settings as it is sent (two when the server refuses
    /// <see cref="SharedSnapshotSetting"/>). Internal, and unset outside tests.
    /// </summary>
    internal Action<string, IReadOnlyDictionary<string, object>>? ProfileStacksSent { get; set; }

    // The query settings of a flame graph: its aggregations by stack spill past ProfileSpillBytes.
    private Dictionary<string, object> ProfileSettings()
    {
        var settings = new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = ProfileSpillBytes };
        AddTwoLevelAggregation(settings);
        return settings;
    }

    public async Task AppendAsync(IReadOnlyList<ProfileSample> samples, CancellationToken cancellationToken = default)
    {
        if (samples.Count == 0)
        {
            return;
        }

        var rows = samples.Select(s => new object?[]
        {
            Microseconds(s.Timestamp),
            Microseconds(s.EndTime),
            s.Service,
            s.Environment,
            s.Type,
            s.Unit,
            s.StackId,
            s.Stack.ToArray(),
            s.StackSize,
            s.Value,
            s.TraceId,
            s.SpanId,
            JsonSerializer.Serialize(s.Labels),
            new Dictionary<string, string>(s.Resource),
            s.ProfileId,
            Microseconds(s.IngestedAt),
            s.ApiKeyId,
        });

        await _client.InsertBinaryAsync("profile_samples", ProfileColumnNames, rows!, InsertOptionsFor(samples.Count), cancellationToken);
    }

    public async Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(query.From, query.To, parameters, "timestamp");
        conditions.AddRange(ProfileScope(query.Scope, parameters));
        parameters.AddParameter("limit", query.Limit);
        // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query.
        // The profiles are counted approximately past 4,000 (uniqCombined64: exact up to that, then a
        // HyperLogLog within about 1%), in at most about 100 KiB per type: uniqExact kept every profile id of the range
        // in memory (#330). The count only picks the type a page opens on.
        var sql =
            "SELECT service, profile_type, unit, uniqCombined64(profile_id) AS p_profiles, " + ClampedSum("sum(toInt128(value))") + " AS p_total, max(timestamp) AS p_last FROM profile_samples"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + " GROUP BY service, profile_type, unit ORDER BY service NULLS LAST, profile_type, unit LIMIT {limit:UInt32}";

        return await ReadAsync(sql, parameters, async reader =>
        {
            var types = new List<ProfileTypeInfo>();
            while (await reader.ReadAsync(cancellationToken))
            {
                types.Add(new ProfileTypeInfo(
                    NullableString(reader, 0),
                    reader.GetString(1),
                    reader.GetString(2),
                    Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
                    Utc(reader.GetValue(5))));
            }

            return types;
        }, cancellationToken);
    }

    public async Task<ProfileStacks> ReadStacksAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var where = ProfileConditions(filter, overlapping: true, parameters);
        parameters.AddParameter("max_size", Math.Max(0, maxSize));
        // One aggregation of the light columns by stack gives the total, the stack count and the top stacks with their
        // stored sizes: groupArraySorted keeps the `limit` largest by value (ties on stack_id, as in DuckDB, so the cut is
        // the same stack), and p_read is the size read up to and including each. Only the stacks within max_size have their
        // frames read: the same top again picks their rows. The first stack past it comes back without frames (for the
        // total and count when no stack fits) and ends the read. A stack within the budget that finds no frames (the reads
        // disagreeing, below) is kept by the LEFT JOIN (p_found 0, or null with join_use_nulls): it is left out, its value
        // counts in the root's self and, as fewer stacks come back than matched, the flame graph says it was truncated.
        // What grows with the stacks in range is the aggregation by stack, which spills to disk past ProfileSpillBytes
        // (#320); above it, the top is one row of at most limit entries (FlameGraph.MaxStacks). (Windows over every stack,
        // OVER () in one partition, held a row per stack in memory, spilled or not.)
        // The total, the count and the ranking come out of the same read of the table, so they agree whatever is inserted
        // meanwhile: no stack over the total, none in the total missing from the ranking. The frames are read apart (the
        // top again picking the stacks, then their rows): rows inserted in between can only change which top stacks find
        // theirs (left out, as above), and not even that on a server that takes one snapshot of the table for the whole
        // query (SharedSnapshotSetting). A server that refuses it gets the same query again without it.
        var limit = Math.Max(1, maxStacks).ToString(CultureInfo.InvariantCulture);
        // Each stack is one UInt256, ordered as (sum descending, stack_id, size): 2^127 - sum (a sum of Int64 values, well
        // within Int128), then the id, then the size (UInt32), in bits 96 and up, 32 to 95 and below 32. groupArraySorted
        // keeps numbers in an array of their own; a tuple it keeps as generic values, compared one by one, which made the
        // flame graph three times slower than windows over every stack at a million stacks (#320).
        const string Offset = "toInt256('170141183460469231731687303715884105728')";
        const string Shift96 = "toUInt256('79228162514264337593543950336')";
        const string Shift32 = "toUInt256(4294967296)";
        var top =
            $$"""
            SELECT p_all, p_stacks, toUInt64(intDiv(p_entry, {{Shift32}}) % toUInt256('18446744073709551616')) AS p_id,
                   toInt128({{Offset}} - toInt256(intDiv(p_entry, {{Shift96}}))) AS p_sum,
                   toUInt64(p_entry % {{Shift32}}) AS p_size, p_read
            FROM (
                SELECT sum(p_part) AS p_all, count() AS p_stacks,
                       groupArraySorted({{limit}})(
                           toUInt256({{Offset}} - toInt256(p_part)) * {{Shift96}} + toUInt256(p_part_id) * {{Shift32}} + toUInt256(p_part_size)) AS p_list
                FROM (
                    SELECT stack_id AS p_part_id, sum(toInt128(value)) AS p_part, toUInt64(max(stack_size)) AS p_part_size
                    FROM profile_samples WHERE {{where}} GROUP BY stack_id
                )
            )
            ARRAY JOIN p_list AS p_entry, arrayCumSum(arrayMap(p_e -> toUInt64(p_e % {{Shift32}}), p_list)) AS p_read
            """;
        var sql =
            $$"""
            SELECT {{ClampedSum("p_sum")}} AS p_value, {{ClampedSum("p_all")}} AS p_total, p_stacks, p_stack, toInt64(p_read) AS p_read_size, p_found
            FROM ({{top}}) AS p_top
            LEFT JOIN (
                SELECT stack_id AS p_frames_id, any(stack) AS p_stack, toUInt8(1) AS p_found FROM profile_samples
                WHERE {{where}} AND stack_id IN (SELECT p_id FROM ({{top}}) WHERE p_read <= {max_size:UInt64}) GROUP BY stack_id
            ) AS p_frames ON p_top.p_id = p_frames.p_frames_id
            WHERE p_read - p_size <= {max_size:UInt64}
            ORDER BY p_sum DESC, p_id
            """;
        var (stacks, total, count) = await ReadSpillingSortAsync(sql, parameters, async reader =>
        {
            var result = new List<StackValue>();
            var names = new FrameNames();
            long all = 0, distinct = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                all = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                distinct = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture);
                if (Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) > maxSize)
                {
                    break; // the rest count in the root's self; DuckDB stops at the same stack
                }

                if (reader.GetValue(5) is DBNull || Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture) == 0)
                {
                    continue;
                }

                var frames = names.Share(((System.Collections.IEnumerable)reader.GetValue(3)).Cast<object>().Select(f => f.ToString()!));
                result.Add(new StackValue(frames, Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture)));
            }

            return (result, all, distinct);
        }, ProfileSettings(), smallSortBlocks: false, cancellationToken, sending: ProfileStacksSent, sortByBytes: false, sharedSnapshot: AskForSharedSnapshot);

        return new ProfileStacks(stacks, total, count);
    }

    public async Task<IReadOnlyList<ProfilePoint>> ReadSeriesAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var where = ProfileConditions(filter, overlapping: false, parameters);
        parameters.AddParameter("step", (long)step.TotalMilliseconds);
        var sql =
            $"SELECT {ClickHouseDialect.Instance.TimeBucket("timestamp", "{step:Int64}")} AS p_time, " + ClampedSum("sum(toInt128(value))") + " AS p_value "
            + $"FROM profile_samples WHERE {where} GROUP BY p_time ORDER BY p_time";

        return await ReadAsync(sql, parameters, async reader =>
        {
            var points = new List<ProfilePoint>();
            while (await reader.ReadAsync(cancellationToken))
            {
                points.Add(new ProfilePoint(Utc(reader.GetValue(0)), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
            }

            return points;
        }, cancellationToken);
    }

    /// <summary>Rows and bytes on disk of the profile samples table (active parts).</summary>
    public Task<(long Rows, long Bytes)> GetProfileUsageAsync(CancellationToken cancellationToken = default) => GetUsageAsync("profile_samples", cancellationToken);

    // As the embedded store's: overlapping (flame graphs) reads from ReadFrom and keeps profiles that start in the range
    // or end after its start; else (series) those starting in the range. Both bounds prune partitions.
    private static string ProfileConditions(ProfileFilter filter, bool overlapping, ClickHouseParameterCollection parameters)
    {
        var conditions = new List<string> { "profile_type = {type:String}", "unit = {unit:String}" };
        parameters.AddParameter("type", filter.Type);
        parameters.AddParameter("unit", filter.Unit);
        if (filter.From is { } from)
        {
            var bound = ClickHouseDialect.Bound("{from:DateTime64(9, 'UTC')}", from);
            parameters.AddParameter("from", Microseconds(from));
            if (overlapping && filter.ReadFrom is { } readFrom)
            {
                parameters.AddParameter("read_from", Microseconds(readFrom));
                conditions.Add($"timestamp >= {ClickHouseDialect.Bound("{read_from:DateTime64(9, 'UTC')}", readFrom)} AND (timestamp >= {bound} OR end_time > {bound})");
            }
            else
            {
                conditions.Add($"timestamp >= {bound}");
            }
        }

        if (filter.To is { } to)
        {
            conditions.Add($"timestamp < {ClickHouseDialect.Bound("{to:DateTime64(9, 'UTC')}", to)}");
            parameters.AddParameter("to", Microseconds(to));
        }

        if (filter.Service is not null)
        {
            conditions.Add("service = {service:String}");
            parameters.AddParameter("service", filter.Service);
        }

        // A span id alone picks the span: some integrations label samples with span_id only.
        if (filter.SpanId is not null)
        {
            conditions.Add("span_id = {span_id:String}");
            parameters.AddParameter("span_id", filter.SpanId);
        }
        else if (filter.TraceId is not null)
        {
            conditions.Add("trace_id = {trace_id:String}");
            parameters.AddParameter("trace_id", filter.TraceId);
        }

        conditions.AddRange(ProfileScope(filter.Scope, parameters));
        return string.Join(" AND ", conditions);
    }

    // A caller's scope (ProfileTypeQuery.Scope, ProfileFilter.Scope): it names only the timestamp, service, environment
    // and resource, columns the samples have as the events do, so it translates as for events.
    private static IEnumerable<string> ProfileScope(Predicate? scope, ClickHouseParameterCollection parameters)
    {
        if (scope is null)
        {
            return [];
        }

        var translated = SqlTranslator.Translate(scope, ClickHouseDialect.Instance, "scope");
        AddParameters(parameters, translated.Parameters);
        return [$"({translated.Sql})"];
    }

    // An Int128 sum clamped to ±2^53 as Int64, as the embedded store's: totals stay exact in JSON, and never wrap.
    private static string ClampedSum(string sum) =>
        $"toInt64(greatest(least({sum}, toInt128({ProfileSample.MaxValue})), toInt128(-{ProfileSample.MaxValue})))";
}
