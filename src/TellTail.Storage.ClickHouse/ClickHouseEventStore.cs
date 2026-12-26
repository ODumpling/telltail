using System.Buffers;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

/// <summary>
/// Event, span and metric store on ClickHouse: <c>events</c>, <c>spans</c> and <c>metric_points</c> tables (MergeTree, daily partitions; see
/// <see cref="ClickHouseSchema"/>). Each batch is one bulk RowBinary insert per table; searches are newest-first keyset
/// queries; retention sets each table's TTL and drops whole expired days.
/// A search, aggregate or trace query that is cancelled, or fails on the client (e.g. the connection string's own
/// <c>Timeout</c> runs out first), is killed on the server (<see cref="ReadAsync{T}"/>), and its response body is read
/// with its cancellation token (<see cref="ClickHouseHttp"/>), so a body that stalls doesn't outlive the read.
/// </summary>
public sealed partial class ClickHouseEventStore : IEventStore, IEventQuery, IDisposable
{
    private const string Columns =
        "timestamp, ingested_at, id, level, message_template, message, template_hash, exception, " +
        "service, environment, trace_id, span_id, attributes, resource, api_key_id, error_group, pattern";

    private static readonly string[] ColumnNames = Columns.Split(", ");

    // Ties on timestamp page in the same id order as the embedded store and `@Id` ranges.
    private static readonly string IdOrder = ClickHouseDialect.Instance.UuidOrder("id");

    // How long a kill may take, whatever the connection string's Timeout (a short one may be what cut the query off).
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The most query text (bytes) reads allow ClickHouse to parse: <c>max_query_size</c> (see <see cref="ReadSettings"/>).</summary>
    internal const int MaxReadQuerySize = 16 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly ClickHouseClient _client;
    private readonly ClickHouseClient _killer;
    private IReadOnlyDictionary<string, string> _querySettings = new Dictionary<string, string>(StringComparer.Ordinal);

    private ClickHouseEventStore(string connectionString, Action<HttpRequestMessage>? sending = null, TimeSpan? timeout = null)
    {
        var settings = ClickHouseConnections.Settings(connectionString);
        if (timeout is { } limit)
        {
            settings = new ClickHouseClientSettings(settings) { Timeout = limit };
        }

        _http = ClickHouseHttp.CreateClient(settings, sending);
        _client = new ClickHouseClient(new ClickHouseClientSettings(settings) { HttpClient = _http });
        _killer = new ClickHouseClient(new ClickHouseClientSettings(settings) { Timeout = KillTimeout });
    }

    /// <summary>
    /// Migrates the schema (creating the database and tables if needed) and returns a store on it, with the options'
    /// spill limits and block size, and the ways of spilling the server takes best (<see cref="LimitByInOrder"/>,
    /// <see cref="SpillAggregationsByKeys"/>).
    /// </summary>
    public static async Task<ClickHouseEventStore> OpenAsync(ClickHouseOptions options, CancellationToken cancellationToken = default)
    {
        await ClickHouseSchema.MigrateAsync(options, cancellationToken);
        var store = new ClickHouseEventStore(options.ConnectionString)
        {
            TraceSpillBytes = options.TraceSpillBytes,
            ServicePerformanceSpillBytes = options.ServicePerformanceSpillBytes,
            ServiceMapSpillBytes = options.ServiceMapSpillBytes,
            SpilledSortBlockBytes = options.SpilledSortBlockBytes,
            QuerySettings = options.QuerySettings,
            SpillThreads = options.SpillThreads,
        };
        try
        {
            await store.CheckQuerySettingsAsync(cancellationToken);
            await store.ReadServerSpillingAsync(cancellationToken);
        }
        catch
        {
            store.Dispose();
            throw;
        }

        return store;
    }

    /// <summary>
    /// The operator's settings for reads (<see cref="ClickHouseOptions.QuerySettings"/>), a name in capitals in lower case
    /// and others as written, a profile first; the store's
    /// own settings for a read win over them (<see cref="ReadSettings"/>). Set as the store opens; settable so tests set
    /// them on a store they connect.
    /// </summary>
    internal IReadOnlyDictionary<string, string> QuerySettings
    {
        get => _querySettings;
        // A profile first: ClickHouse applies a request's settings in order, and a profile sets everything it names where
        // it comes, so after them (configuration lists keys sorted) it would undo the operator's explicit ones. Dictionaries
        // built and only added to keep their order, which every copy of these (OperatorSettings, ReadSettings) is.
        // A name in capitals (an environment variable's, often) in lower case, as ClickHouse's own are; others as written,
        // since ClickHouse's names are case-sensitive and a user-defined one (custom_TenantId) may mix cases.
        set => _querySettings = value.OrderBy(s => s.Key.Equals(ProfileSetting, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToDictionary(s => s.Key.Any(char.IsAsciiLetterLower) ? s.Key : s.Key.ToLowerInvariant(), s => s.Value, StringComparer.Ordinal);
    }

    private const string ProfileSetting = "profile";

    // Errors of the moment, not of the settings, which the open-time check (CheckQuerySettingsAsync) passes on as they
    // are: TIMEOUT_EXCEEDED, TOO_SLOW, TOO_MANY_SIMULTANEOUS_QUERIES, NO_FREE_CONNECTION, SOCKET_TIMEOUT, NETWORK_ERROR,
    // MEMORY_LIMIT_EXCEEDED, QUERY_WAS_CANCELLED.
    private static readonly int[] TransientErrors = [159, 160, 202, 203, 209, 210, 241, 394];

    /// <summary>
    /// MEMORY_LIMIT_EXCEEDED for the user's or the server's memory ("Memory limit (for user) exceeded", "(total)", "User
    /// memory limit", the overcommit tracker), not the query's own cap ("(for query)", "Query memory limit").
    /// </summary>
    public static bool OthersMemory(string message) =>
        message.Contains("(total)", StringComparison.OrdinalIgnoreCase) || message.Contains("for user", StringComparison.OrdinalIgnoreCase)
        || message.Contains("user memory", StringComparison.OrdinalIgnoreCase) || message.Contains("overcommit", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads, under <see cref="QuerySettings"/>, the overflow modes and <c>limit</c>/<c>offset</c> in force (a profile's
    /// among them), so a setting the server doesn't know, or that the user's profile doesn't let it change, or one that
    /// would make reads stop short without an error, fails the store as it opens rather than every read. Skipped without
    /// <see cref="QuerySettings"/>: the user's own settings are then the operator's to answer for, as before.
    /// </summary>
    internal async Task CheckQuerySettingsAsync(CancellationToken cancellationToken)
    {
        if (_querySettings.Count == 0)
        {
            return;
        }

        var settings = $"{ClickHouseOptions.SectionName}:{nameof(ClickHouseOptions.QuerySettings)} ({string.Join(", ", _querySettings.Keys)})";
        List<string> cutting;
        try
        {
            // A read under them, which also says whether they (a profile among them) make reads stop short without an
            // error, as ClickHouseOptions.Validate refuses for the ones named outright.
            cutting = await ReadAsync(
                "SELECT name, value FROM system.settings WHERE ((endsWith(name, '_overflow_mode') OR endsWith(name, '_overflow_mode_leaf')) AND value != 'throw') "
                + "OR (name IN ('limit', 'offset') AND value != '0') OR (name IN ('additional_table_filters', 'additional_result_filter') AND trim(value) NOT IN ('', '{}', '[]')) ORDER BY name",
                null,
                async reader =>
                {
                    var found = new List<string>();
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        found.Add($"{reader.GetString(0)}={reader.GetString(1)}");
                    }

                    return found;
                },
                cancellationToken);
        }
        catch (Exception ex) when ((ex as ClickHouseServerException ?? (ex as QueryTimeoutException)?.InnerException as ClickHouseServerException) is { } e
            && OwnCapsFor(e).ToList() is [_, ..] limits)
        {
            // Of the moment, unless the operator's own cap is why: a max_memory_usage or max_execution_time a read can't
            // run under at all (or a profile's). ReadAsync has made an execution timeout a QueryTimeoutException already.
            throw new InvalidOperationException(
                $"ClickHouse stopped a read under {settings}, which may be too low ({string.Join(", ", limits)}): {e.Message.Split('\n')[0].Trim()}", e);
        }
        catch (ClickHouseServerException e) when (!TransientErrors.Contains(ServerErrorCode(e)))
        {
            // Blamed on the operator's settings when ClickHouse names one (or its value: a profile); otherwise it may be
            // one of the store's own a constrained user can't change, which only shows now that a read is checked.
            var message = e.Message.Split('\n')[0].Trim();
            var named = _querySettings.Any(s => message.Contains(s.Key, StringComparison.OrdinalIgnoreCase)
                || (s.Key == ProfileSetting && message.Contains(s.Value, StringComparison.OrdinalIgnoreCase)));
            throw new InvalidOperationException(
                named ? $"ClickHouse refused {settings}: {message}" : $"ClickHouse refused a read under {settings} and the store's own settings: {message}", e);
        }

        if (cutting.Count > 0)
        {
            throw new InvalidOperationException(
                $"Reads under {settings} would stop short without an error ({string.Join(", ", cutting)}, from a profile or the user's settings): leave overflow modes at throw, limit and offset at 0, and additional_table_filters and additional_result_filter unset or empty.");
        }
    }

    // The operator's settings that may be why a read failed with e: the query's own memory cap (not the user's or the
    // server's memory) or its execution time, set outright or by a profile. None for any other error.
    private IEnumerable<string> OwnCapsFor(ClickHouseServerException e)
    {
        var code = ServerErrorCode(e);
        string[] caps = code == MemoryLimitExceeded && !OthersMemory(e.Message) ? [QueryMemorySetting]
            : (code == TimeoutExceeded && e.Message.Contains("Timeout exceeded: elapsed", StringComparison.Ordinal)) || code == TooSlow ? [ExecutionTimeSetting]
            : [];
        return caps.Length == 0 ? [] : _querySettings.Keys.Where(k => caps.Contains(k) || k == ProfileSetting);
    }

    private const int TooSlow = 160;

    /// <summary>A store on <paramref name="connectionString"/> without touching the server (tests).</summary>
    internal static ClickHouseEventStore Connect(string connectionString) => new(connectionString);

    /// <summary>
    /// A store on <paramref name="connectionString"/>, as <see cref="Connect(string)"/>, that shows each request its
    /// reads and writes send to <paramref name="sending"/> first (tests).
    /// </summary>
    internal static ClickHouseEventStore Connect(string connectionString, Action<HttpRequestMessage> sending) => new(connectionString, sending);

    /// <summary>
    /// A store on <paramref name="connectionString"/>, as <see cref="Connect(string)"/>, whose requests may take up to
    /// <paramref name="timeout"/> (an event migration's copy of a rollup's rows), whatever the connection string says.
    /// </summary>
    internal static ClickHouseEventStore Connect(string connectionString, TimeSpan timeout) => new(connectionString, timeout: timeout);

    public async Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0)
        {
            return;
        }

        var rows = events.Select(e => new object?[]
        {
            Microseconds(e.Timestamp),
            e.IngestedAt.UtcDateTime,
            e.Id,
            e.Level,
            e.MessageTemplate,
            e.Message,
            e.TemplateHash,
            e.Exception,
            e.Service,
            e.Environment,
            e.TraceId,
            e.SpanId,
            AttributesJson(e.Attributes),
            new Dictionary<string, string>(e.Resource),
            e.ApiKeyId,
            e.ErrorGroup,
            e.Pattern,
        });

        await _client.InsertBinaryAsync("events", ColumnNames, rows!, InsertOptionsFor(events.Count), cancellationToken);
    }

    public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(search.From, search.To, parameters, "timestamp");
        var oldestFirst = search.Order == EventOrder.OldestFirst;
        if (search.After is { } after)
        {
            // The plain `<=` / `>=` lets the timestamp minmax indexes prune.
            var at = ClickHouseDialect.Bound("{after_ts:DateTime64(9, 'UTC')}", after.Timestamp);
            conditions.Add(oldestFirst
                ? $"timestamp >= {at} AND (timestamp > {at} OR {IdOrder} > {{after_id:String}})"
                : $"timestamp <= {at} AND (timestamp < {at} OR {IdOrder} < {{after_id:String}})");
            // Exact, not truncated: rows stored before timestamps were truncated keep 100 ns precision.
            parameters.AddParameter("after_ts", after.Timestamp.UtcDateTime);
            parameters.AddParameter("after_id", after.Id.ToString());
        }

        if (search.Filter is not null)
        {
            var tql = SqlTranslator.Translate(search.Filter, ClickHouseDialect.Instance, now: search.Now);
            conditions.Add(tql.Sql);
            AddParameters(parameters, tql.Parameters);
        }

        parameters.AddParameter("limit", search.Limit);
        var sql = $"SELECT {Columns} FROM events"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + (oldestFirst ? $" ORDER BY timestamp, {IdOrder} LIMIT {{limit:UInt32}}" : $" ORDER BY timestamp DESC, {IdOrder} DESC LIMIT {{limit:UInt32}}");

        return await ReadAsync(sql, parameters, async reader =>
        {
            var results = new List<LogEvent>(search.Limit);
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new LogEvent
                {
                    Timestamp = Utc(reader.GetValue(0)),
                    IngestedAt = Utc(reader.GetValue(1)),
                    Id = reader.GetGuid(2),
                    Level = reader.GetString(3),
                    MessageTemplate = reader.GetString(4),
                    Message = reader.GetString(5),
                    TemplateHash = Convert.ToUInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
                    Exception = NullableString(reader, 7),
                    Service = NullableString(reader, 8),
                    Environment = NullableString(reader, 9),
                    TraceId = NullableString(reader, 10),
                    SpanId = NullableString(reader, 11),
                    Attributes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.GetString(12))!,
                    Resource = (Dictionary<string, string>)reader.GetValue(13),
                    ApiKeyId = reader.IsDBNull(14) ? null : Convert.ToUInt32(reader.GetValue(14), CultureInfo.InvariantCulture),
                    ErrorGroup = NullableString(reader, 15),
                    Pattern = NullableString(reader, 16),
                });
            }

            return results;
        }, cancellationToken);
    }

    public async Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(aggregation.From, aggregation.To, parameters, "timestamp");
        if (aggregation.Ranges is { } ranges)
        {
            // Each range as bounds of its own, so the primary key and partitions prune by them.
            conditions.Add(ranges.Count == 0 ? "false" : "(" + string.Join(" OR ", ranges.Select((range, i) =>
            {
                parameters.AddParameter($"range_from_{i}", Microseconds(range.From));
                parameters.AddParameter($"range_to_{i}", Microseconds(range.To));
                return $"(timestamp >= {ClickHouseDialect.Bound($"{{range_from_{i}:DateTime64(9, 'UTC')}}", range.From)}"
                    + $" AND timestamp < {ClickHouseDialect.Bound($"{{range_to_{i}:DateTime64(9, 'UTC')}}", range.To)})";
            })) + ")");
        }

        var statement = SqlTranslator.TranslateAggregate(aggregation.Query, ClickHouseDialect.Instance, "events", conditions, "{limit:UInt32}", now: aggregation.Now);
        AddParameters(parameters, statement.Parameters);
        parameters.AddParameter("limit", aggregation.RowsToRead);

        try
        {
            return await ReadAggregateAsync(statement.Sql, parameters, aggregation, cancellationToken);
        }
        catch (Exception e) when (JoinRowsExceeded(e))
        {
            throw new QueryTooLargeException(SqlTranslator.JoinRowsMessage);
        }
    }

    // A joined query past its cap stops the query with the translator's marker: throwIf's own error
    // (FUNCTION_THROW_IF_VALUE_IS_NON_ZERO), wherever the driver reports it; not another error that quotes the statement,
    // marker and all (Opus r1).
    private static bool JoinRowsExceeded(Exception? e) =>
        e is not null && ((e is ClickHouseServerException server && ServerErrorCode(server) == ThrowIfNonZero
            && e.Message.Contains(SqlTranslator.JoinRowsMarker, StringComparison.Ordinal)) || JoinRowsExceeded(e.InnerException));

    private const int ThrowIfNonZero = 395;

    private Task<AggregateResult> ReadAggregateAsync(
        string sql, ClickHouseParameterCollection parameters, EventAggregation aggregation, CancellationToken cancellationToken)
    {
        var columns = aggregation.Query.Columns;
        return ReadAsync(sql, parameters, async reader =>
        {
            var rows = new List<object?[]>();
            while (await reader.ReadAsync(cancellationToken))
            {
                if (rows.Count == aggregation.Limit)
                {
                    return new AggregateResult(columns, rows, Truncated: true);
                }

                var row = new object?[columns.Count];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = reader.IsDBNull(i) ? null : columns[i].Type switch
                    {
                        ColumnType.Time => Utc(reader.GetValue(i)),
                        ColumnType.String => reader.GetString(i),
                        ColumnType.Number => Finite(Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture)),
                        _ => AggregateResult.JsonValue(reader.GetString(i)),
                    };
                }

                rows.Add(row);
            }

            return new AggregateResult(columns, rows, Truncated: false);
        }, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The newest events via <see cref="SearchAsync"/>, so the sample costs one page.</remarks>
    public async Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
        PropertyCatalog.FromEvents(await SearchAsync(new EventSearch { Limit = sampleSize }, cancellationToken));

    /// <summary>
    /// Drops every daily partition that ends at or before its cutoff (whole days only, so no newer row goes), so a
    /// shorter limit takes effect at once, then maps the policy to each table's TTL (<c>events</c>,
    /// <c>metric_points</c> and <c>profile_samples</c> by timestamp, <c>spans</c> by start; none when kept forever), so ClickHouse also removes expired rows on merges.
    /// </summary>
    /// <remarks>
    /// Each pass ends by making sure TTL merges run on a table the policy gives a TTL (after its own TTL change, so they
    /// never resume under expiries the new TTL hasn't recalculated): a process that crashed while changing a TTL
    /// (<see cref="SetTtlAsync"/>) leaves them stopped until ClickHouse restarts. Skipped unless the table's TTL is
    /// already the policy's and no TTL materialize is pending (another node's TTL change may be pending).
    /// </remarks>
    public async Task<RetentionResult> ApplyRetentionAsync(RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // Each table on its own: one whose drop or TTL change keeps failing doesn't hold off the other's restart.
        (int Partitions, long Rows, long Bytes) events = default, spans = default, metrics = default, profiles = default;
        ExceptionDispatchInfo? failure = null;
        var eventsApplied = false;
        foreach (var (table, column, age) in new[]
        {
            ("events", "timestamp", policy.Events), ("spans", "start", policy.Spans), ("metric_points", "timestamp", policy.Metrics),
            ("profile_samples", "timestamp", policy.Profiles),
        })
        {
            try
            {
                try
                {
                    var dropped = await DropExpiredPartitionsAsync(table, now - age, cancellationToken);
                    switch (table)
                    {
                        case "events":
                            events = dropped;
                            break;
                        case "spans":
                            spans = dropped;
                            break;
                        case "metric_points":
                            metrics = dropped;
                            break;
                        default:
                            profiles = dropped;
                            break;
                    }
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    // E.g. a partition over max_partition_size_to_drop: the TTL still applies, and merges still restart.
                    failure ??= ExceptionDispatchInfo.Capture(e);
                }

                await SetTtlAsync(table, column, age, cancellationToken);
                eventsApplied |= table == "events";
                // Without a TTL there is nothing for TTL merges to do (and no SYSTEM privilege is needed).
                if (age is not null)
                {
                    await StartTtlMergesAsync(table, column, age, cancellationToken);
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                failure ??= ExceptionDispatchInfo.Capture(e);
            }
        }

        if (failure is { } failed && eventsApplied)
        {
            // The events' TTL is the policy's, whatever failed: none deletes them by an earlier one.
            throw new RetentionIncompleteException(failed.SourceException);
        }

        failure?.Throw();
        return new RetentionResult(
            now - policy.Events, events.Partitions + spans.Partitions + metrics.Partitions + profiles.Partitions,
            events.Rows + spans.Rows + metrics.Rows + profiles.Rows, events.Bytes + spans.Bytes + metrics.Bytes + profiles.Bytes, now - policy.Spans)
        {
            SpansDeleted = spans.Rows,
            MetricPointsDeleted = metrics.Rows,
            MetricsCutoff = now - policy.Metrics,
            ProfileSamplesDeleted = profiles.Rows,
            ProfilesCutoff = now - policy.Profiles,
        };
    }

    private const int AccessDenied = 497;

    // Only once the table's TTL is the policy's and no TTL materialize (the mutation a TTL change runs) is pending on it:
    // the expiries are then the policy's, so resumed merges drop only what it expires. Other mutations don't matter. Otherwise a TTL change is pending (this pass's ALTER the
    // client gave up on, or another node's that hasn't been sent or materialized yet; a manual run isn't limited to the
    // leader) and the restart waits for a later pass. A change that keeps failing holds it off too, erring on keeping data.
    private async Task StartTtlMergesAsync(string table, string column, TimeSpan? age, CancellationToken cancellationToken)
    {
        // The mutations count below reads a body too (CreateTableQueryAsync's bound ended when it returned).
        ClickHouseHttp.ReadBodiesWith(cancellationToken);
        if (!HasTtl(await CreateTableQueryAsync(table, cancellationToken), TtlClause(column, age)))
        {
            return;
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", table);
        var running = Convert.ToInt64(
            await _client.ExecuteScalarAsync(
                "SELECT count() FROM system.mutations WHERE database = currentDatabase() AND table = {table:String} AND NOT is_done AND command LIKE '%MATERIALIZE TTL%'",
                parameters, null, cancellationToken),
            CultureInfo.InvariantCulture);
        if (running == 0)
        {
            try
            {
                // Not cancelled once sent: the server could still run it after the pass (and its cross-node lock) ended.
                await _client.ExecuteNonQueryAsync($"SYSTEM START TTL MERGES {table}", null, null, CancellationToken.None);
            }
            catch (ClickHouseServerException e) when (e.ErrorCode == AccessDenied)
            {
                // Without the grant TellTail can't have stopped them either (a TTL change needs it), so they run.
            }
        }
    }

    // A TTL must be a DateTime (DateTime64 needs a newer server than the oldest supported), which ends at
    // 2106-02-07 06:28:15 and wraps around past it. So the expiry is computed on the DateTime64 column (which holds any
    // stored time plus the longest retention) and clamped to the last DateTime: a row stored after 2106 or kept past it
    // then expires no earlier than 2106, instead of at a wrapped time (1970 or so) that removes it at once.
    private static string? TtlClause(string column, TimeSpan? age) => age switch
    {
        null => null,
        { } a when a.Ticks % TimeSpan.TicksPerDay == 0 => Ttl(column, $"toIntervalDay({(long)a.TotalDays})"),
        { } a => Ttl(column, $"toIntervalSecond({(long)a.TotalSeconds})"),
    };

    private static string Ttl(string column, string interval) =>
        $"TTL toDateTime(least({column} + {interval}, toDateTime64('2106-02-07 06:28:15', 9, 'UTC')))";

    // ClickHouse prints the TTL as written by TtlClause.
    private static bool HasTtl(string createTableQuery, string? ttl) => ttl is null
        ? !createTableQuery.Contains(" TTL ", StringComparison.Ordinal)
        : createTableQuery.Contains(ttl + " ", StringComparison.Ordinal) || createTableQuery.EndsWith(ttl, StringComparison.Ordinal);

    private async Task<string> CreateTableQueryAsync(string table, CancellationToken cancellationToken)
    {
        ClickHouseHttp.ReadBodiesWith(cancellationToken);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", table);
        using var reader = await _client.ExecuteReaderAsync(
            "SELECT create_table_query FROM system.tables WHERE database = currentDatabase() AND name = {table:String}",
            parameters, null, cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.GetString(0);
    }

    // Only when it differs. A new TTL is materialized before TTL merges
    // resume: parts keep the expiry computed under the old TTL until then, and a TTL merge would drop a part whose old
    // expiry has passed even if the new limit keeps it. The tables only recalculate expiries on materialize (schema).
    private async Task SetTtlAsync(string table, string column, TimeSpan? age, CancellationToken cancellationToken)
    {
        var ttl = TtlClause(column, age);
        var alter = HasTtl(await CreateTableQueryAsync(table, cancellationToken), ttl) ? null : ttl is null ? "REMOVE TTL" : "MODIFY " + ttl;
        if (alter is null)
        {
            return;
        }

        // Not cancelled midway: merges must neither stay paused nor resume before the expiries are recalculated. If the
        // ALTER fails on the client (e.g. a short connection Timeout) it may still be running: merges then resume only
        // once no change is running (this or a later pass).
        cancellationToken.ThrowIfCancellationRequested();
        var altered = false;
        try
        {
            await _client.ExecuteNonQueryAsync($"SYSTEM STOP TTL MERGES {table}", null, null, CancellationToken.None);
            await _client.ExecuteNonQueryAsync($"ALTER TABLE {table} {alter} SETTINGS materialize_ttl_after_modify = 1, mutations_sync = 1, alter_sync = 1", null, null, CancellationToken.None);
            altered = true;
        }
        finally
        {
            if (altered)
            {
                await _client.ExecuteNonQueryAsync($"SYSTEM START TTL MERGES {table}", null, null, CancellationToken.None);
            }
            else
            {
                try
                {
                    await StartTtlMergesAsync(table, column, age, CancellationToken.None);
                }
                catch (Exception)
                {
                    // The ALTER's failure is the one to report; a later pass restarts them.
                }
            }
        }
    }

    private async Task<(int Partitions, long Rows, long Bytes)> DropExpiredPartitionsAsync(
        string table, DateTimeOffset? cutoff, CancellationToken cancellationToken)
    {
        // No partition is older than 1970 (ingest stores nothing earlier), and toDate() would wrap an earlier cutoff
        // (a retention longer than the time since 1970) around to 2106 or so, past every partition.
        if (cutoff is null || cutoff < DateTimeOffset.UnixEpoch)
        {
            return (0, 0, 0);
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", table);
        parameters.AddParameter("cutoff", cutoff.Value.UtcDateTime);
        ClickHouseHttp.ReadBodiesWith(cancellationToken);
        var expired = new List<(string Id, long Rows, long Bytes)>();
        using (var reader = await _client.ExecuteReaderAsync(
            """
            SELECT partition_id, sum(rows), sum(bytes_on_disk) FROM system.parts
            WHERE database = currentDatabase() AND table = {table:String} AND active
              AND toDate(partition) < toDate({cutoff:DateTime64(9, 'UTC')})
            GROUP BY partition_id
            """,
            parameters, null, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                expired.Add((reader.GetString(0), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)));
            }
        }

        foreach (var (id, _, _) in expired)
        {
            // Partition ids come from the server; a daily partition's is its date as digits.
            if (!id.All(char.IsAsciiDigit))
            {
                throw new InvalidOperationException($"Unexpected partition id '{id}' in the {table} table.");
            }

            await _client.ExecuteNonQueryAsync($"ALTER TABLE {table} DROP PARTITION ID '{id}'", null, null, cancellationToken);
        }

        return (expired.Count, expired.Sum(p => p.Rows), expired.Sum(p => p.Bytes));
    }

    /// <summary>Rows and bytes on disk of the events table (active parts).</summary>
    public Task<(long Rows, long Bytes)> GetUsageAsync(CancellationToken cancellationToken = default) => GetUsageAsync("events", cancellationToken);

    /// <summary>Rows and bytes on disk of the spans table (active parts).</summary>
    public Task<(long Rows, long Bytes)> GetSpanUsageAsync(CancellationToken cancellationToken = default) => GetUsageAsync("spans", cancellationToken);

    private async Task<(long Rows, long Bytes)> GetUsageAsync(string table, CancellationToken cancellationToken)
    {
        ClickHouseHttp.ReadBodiesWith(cancellationToken);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", table);
        using var reader = await _client.ExecuteReaderAsync(
            "SELECT sum(rows), sum(bytes_on_disk) FROM system.parts WHERE database = currentDatabase() AND table = {table:String} AND active",
            parameters, null, cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture));
    }

    public void Dispose()
    {
        _client.Dispose();
        _killer.Dispose();
        _http.Dispose();
    }

    /// <summary>
    /// Runs a read under its own query id (<paramref name="queryId"/>, default a new one) and hands its rows to
    /// <paramref name="read"/>. If <paramref name="cancellationToken"/> cancels, or the read fails on the client for any
    /// other reason (the connection string's own <c>Timeout</c> may be shorter than <c>Query:Timeout</c>; the
    /// connection may drop), the server is told to stop the query through <paramref name="killer"/> (a client whose own
    /// timeout leaves the kill time): dropping the HTTP request alone leaves it running. A <paramref name="client"/> on
    /// <see cref="ClickHouseHttp.CreateClient"/> also reads the response body with <paramref name="cancellationToken"/>,
    /// so a body that stalls ends the read, and closes its connection, when the token cancels. It sends the store's own
    /// read settings, and <paramref name="settings"/> on top; not a store's <see cref="QuerySettings"/> (tests).
    /// </summary>
    internal static Task<T> ReadAsync<T>(
        ClickHouseClient client, ClickHouseClient killer, string sql, ClickHouseParameterCollection? parameters,
        Func<DbDataReader, Task<T>> read, CancellationToken cancellationToken, string? queryId = null,
        IReadOnlyDictionary<string, object>? settings = null) =>
        ReadWithAsync(client, killer, sql, parameters, StoreSettings(settings), read, cancellationToken, queryId);

    /// <summary>
    /// <see cref="ReadAsync{T}(ClickHouseClient, ClickHouseClient, string, ClickHouseParameterCollection?, Func{DbDataReader, Task{T}}, CancellationToken, string?, IReadOnlyDictionary{string, object}?)"/>
    /// with <paramref name="custom"/>, the read's settings as sent.
    /// </summary>
    private static async Task<T> ReadWithAsync<T>(
        ClickHouseClient client, ClickHouseClient killer, string sql, ClickHouseParameterCollection? parameters, Dictionary<string, object> custom,
        Func<DbDataReader, Task<T>> read, CancellationToken cancellationToken, string? queryId)
    {
        var id = queryId ?? Guid.NewGuid().ToString();
        var killed = 0;
        void Kill()
        {
            if (Interlocked.Exchange(ref killed, 1) == 0)
            {
                _ = KillAsync(killer, id);
            }
        }

        // Both paths: a cancellation can end the read (the driver's own callback runs first) before this callback has
        // run, and disposing the registration then drops it.
        using var registration = cancellationToken.Register(Kill);
        ClickHouseHttp.ReadBodiesWith(cancellationToken);
        (sql, parameters) = WithinFieldLimit(sql, parameters, ParameterBudget(client.Settings, custom));
        try
        {
            using var reader = await client.ExecuteReaderAsync(sql, parameters, new QueryOptions { QueryId = id, CustomSettings = custom }, cancellationToken);
            return await read(reader);
        }
        catch
        {
            // After a server-side error the query has already ended; the kill is then a no-op.
            Kill();
            throw;
        }
    }

    /// <summary>
    /// <see cref="ReadAsync{T}(ClickHouseClient, ClickHouseClient, string, ClickHouseParameterCollection?, Func{DbDataReader, Task{T}}, CancellationToken, string?, IReadOnlyDictionary{string, object}?)"/>
    /// with this store's clients and read settings (<see cref="ReadSettings"/>, with <paramref name="settings"/>, the
    /// read's own, on top). A read the connection string's own <c>Timeout</c> cuts off (when it is shorter than
    /// <c>Query:Timeout</c>; the driver's default is 100 s) is killed like any other, and is a
    /// <see cref="QueryTimeoutException"/> (a 503 at the query endpoints), not the HTTP client's cancellation. So is
    /// one ClickHouse stops at an operator's <c>max_execution_time</c> (<see cref="ClickHouseOptions.QuerySettings"/>).
    /// </summary>
    internal async Task<T> ReadAsync<T>(
        string sql, ClickHouseParameterCollection? parameters, Func<DbDataReader, Task<T>> read, CancellationToken cancellationToken, string? queryId = null,
        IReadOnlyDictionary<string, object>? settings = null)
    {
        try
        {
            return await ReadWithAsync(_client, _killer, sql, parameters, ReadSettings(settings), read, cancellationToken, queryId);
        }
        catch (TaskCanceledException e) when (e.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            throw new QueryTimeoutException(_http.Timeout, e);
        }
        catch (ClickHouseServerException e) when (ServerErrorCode(e) == TimeoutExceeded && e.Message.Contains("Timeout exceeded: elapsed", StringComparison.Ordinal)
            && !cancellationToken.IsCancellationRequested)
        {
            throw new QueryTimeoutException(QueryExecutionTimeLimit ?? OperatorExecutionTimeLimit() ?? _http.Timeout, e);
        }
    }

    // TIMEOUT_EXCEEDED, which ClickHouse also uses for some other waits (locks, connections); the one for
    // max_execution_time says "Timeout exceeded: elapsed".
    private const int TimeoutExceeded = 159;

    /// <summary>
    /// <paramref name="exception"/>'s ClickHouse error code: the driver's or, for an error ClickHouse sent after the
    /// response had started (rows already on their way, so the driver's code is 0), the one in its message
    /// (<c>Code: 159. DB::Exception: ...</c>). 0 if neither says.
    /// </summary>
    public static int ServerErrorCode(ClickHouseServerException exception) =>
        exception.ErrorCode != 0 ? exception.ErrorCode
        : ErrorCodeInMessage().Match(exception.Message) is { Success: true } match ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture)
        : 0;

    [GeneratedRegex(@"Code: (\d+)\. DB::Exception")]
    private static partial Regex ErrorCodeInMessage();

    /// <summary>The operator's <c>max_execution_time</c>, when the store's settings couldn't be read as it opened.</summary>
    private TimeSpan? OperatorExecutionTimeLimit() =>
        _querySettings.TryGetValue(ExecutionTimeSetting, out var value) ? Seconds(value) : null;

    // A filter at the length limit can name attributes hundreds of times (a = b or a = b or ..., a + a + ...), and
    // each one is a long JSON walk in SQL: about 1.8 MB of SQL at worst (a % a % ... = b), twice
    // that in a trace search (which writes the filter twice). So reads allow far more query text and syntax tree than
    // ClickHouse's defaults, and parser backtracking as headroom for long chains (a % a % ... = b) and the doubled
    // trace search filter (#210). A new dictionary per query: the client may keep or change the one it is given. A
    // query's own settings (extra) are added, and override these where they set the same one.
    // Selected signals and the filter with them are capped together (SignalFilter.MaxCombinedSize) to stay well within
    // these (#206). Writes that read (a rollup's INSERT ... SELECT) send these, without the operator's QuerySettings.
    private static Dictionary<string, object> StoreSettings(IReadOnlyDictionary<string, object>? extra = null)
    {
        var settings = new Dictionary<string, object>
        {
            ["max_query_size"] = MaxReadQuerySize,
            ["max_ast_elements"] = 5_000_000,
            ["max_expanded_ast_elements"] = 50_000_000,
            ["max_parser_backtracks"] = 20_000_000,

            // Text read as a number (to_number, a JSON number past the 64-bit range, a number the query binds: see
            // ClickHouseDialect.Parameter, #345) to the nearest double, as the embedded store and live tail read it: 25.8's
            // default fast parsing is off by one for some (6.15e-2, 9.8E-05), and reads a number with 20 leading zeros or a
            // subnormal one wrongly; 26.x has it on by default.
            ["precise_float_parsing"] = 1,
        };
        if (extra is not null)
        {
            foreach (var (name, value) in extra)
            {
                settings[name] = value;
            }
        }

        return settings;
    }

    /// <summary>The operator's <see cref="QuerySettings"/> as the driver takes them; null for none.</summary>
    private Dictionary<string, object>? OperatorSettings() =>
        _querySettings.Count == 0 ? null : _querySettings.ToDictionary(s => s.Key, s => (object)s.Value, StringComparer.Ordinal);

    /// <summary>
    /// The settings a read sends: the operator's (<see cref="QuerySettings"/>), then the store's own for every read, then
    /// <paramref name="extra"/>, the read's own; a later one wins where they name the same setting.
    /// </summary>
    private Dictionary<string, object> ReadSettings(IReadOnlyDictionary<string, object>? extra = null)
    {
        var own = StoreSettings(extra);
        if (_querySettings.Count == 0)
        {
            return own;
        }

        var settings = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, value) in _querySettings)
        {
            settings[name] = value;
        }

        foreach (var (name, value) in own)
        {
            settings[name] = value;
        }

        return settings;
    }

    private static async Task KillAsync(ClickHouseClient client, string queryId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(KillTimeout);
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("id", queryId);
            // Outside any session: a session busy with the query would refuse the kill.
            await client.ExecuteNonQueryAsync("KILL QUERY WHERE query_id = {id:String} ASYNC", parameters, new QueryOptions { UseSession = false }, timeout.Token);
        }
        catch (Exception)
        {
            // Best effort: the query may have just finished, or the server is unreachable.
        }
    }

    // One INSERT for the whole batch. A batch may span any number of days (e.g. a backfill), so no partition cap.
    private static InsertOptions InsertOptionsFor(int rows) => new()
    {
        BatchSize = rows,
        CustomSettings = new Dictionary<string, object> { ["max_partitions_per_insert_block"] = 0 },
    };

    private static List<string> TimeConditions(DateTimeOffset? from, DateTimeOffset? to, ClickHouseParameterCollection parameters, string column)
    {
        var conditions = new List<string>(4);
        if (from is not null)
        {
            conditions.Add($"{column} >= {ClickHouseDialect.Bound("{from:DateTime64(9, 'UTC')}", from.Value)}");
            parameters.AddParameter("from", Microseconds(from.Value));
        }

        if (to is not null)
        {
            conditions.Add($"{column} < {ClickHouseDialect.Bound("{to:DateTime64(9, 'UTC')}", to.Value)}");
            parameters.AddParameter("to", Microseconds(to.Value));
        }

        return conditions;
    }

    private static void AddParameters(ClickHouseParameterCollection target, IReadOnlyList<SqlParameter> parameters)
    {
        foreach (var parameter in parameters)
        {
            target.AddParameter(parameter.Name, parameter.Value is DateTimeOffset t ? Microseconds(t) : parameter.Value);
        }
    }

    /// <summary>
    /// The attributes as JSON text, exactly as sent except numbers ClickHouse's JSON functions can't parse (one such
    /// number would hide every attribute of the event): an integer beyond 64 bits becomes its double, a number beyond
    /// the double range the largest finite double of its sign. Numbers compare as doubles anyway.
    /// </summary>
    internal static string AttributesJson(IReadOnlyDictionary<string, JsonElement> attributes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in attributes)
            {
                writer.WritePropertyName(name);
                WriteJson(writer, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteJson(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteJson(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteJson(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Number when !element.TryGetInt64(out _) && !element.TryGetUInt64(out _):
                var raw = element.GetRawText();
                var number = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (double.IsInfinity(number))
                {
                    writer.WriteNumberValue(double.IsPositive(number) ? double.MaxValue : double.MinValue);
                }
                else if (raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0)
                {
                    writer.WriteNumberValue(number);
                }
                else
                {
                    element.WriteTo(writer);
                }

                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    // Timestamps are stored and compared to the microsecond, like the embedded store (and the live-tail predicate).
    private static DateTime Microseconds(DateTimeOffset time) => new(time.UtcTicks - time.UtcTicks % 10, DateTimeKind.Utc);

    // Stored span starts lie in the range a Date holds (ingest refuses others), so the service map's and service
    // performance's bounds are clamped to it: they then always prune partitions (no identity()), and stay in DateTime64's
    // range.
    private static readonly DateTimeOffset StoredFrom = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset StoredTo = new(2149, 6, 7, 0, 0, 0, TimeSpan.Zero);

    private static DateTime StoredMicroseconds(DateTimeOffset time) =>
        Microseconds(time < StoredFrom ? StoredFrom : time > StoredTo ? StoredTo : time);

    private static DateTimeOffset Utc(object value) => value switch
    {
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        DateTimeOffset dto => dto.ToUniversalTime(),
        _ => throw new InvalidCastException($"Expected a timestamp, got {value.GetType().Name}."),
    };

    private static string? NullableString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    // JSON has no infinity (a sum can overflow); report it as no value. -0 is 0, as on every backend.
    private static double? Finite(double value) => !double.IsFinite(value) ? null : value == 0 ? 0 : value;
}
