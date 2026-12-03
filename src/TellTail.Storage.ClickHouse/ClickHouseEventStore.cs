using System.Buffers;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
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
/// Event and span store on ClickHouse: <c>events</c> and <c>spans</c> tables (MergeTree, daily partitions; see
/// <see cref="ClickHouseSchema"/>). Each batch is one bulk RowBinary insert per table; searches are newest-first keyset
/// queries; retention sets each table's TTL and drops whole expired days.
/// A cancelled search, aggregate or trace query is killed on the server (<see cref="KillOnCancel"/>).
/// </summary>
public sealed partial class ClickHouseEventStore : IEventStore, IEventQuery, IDisposable
{
    private const string Columns =
        "timestamp, ingested_at, id, level, message_template, message, template_hash, exception, " +
        "service, environment, trace_id, span_id, attributes, resource, api_key_id";

    private static readonly string[] ColumnNames = Columns.Split(", ");

    // Ties on timestamp page in the same id order as the embedded store and `@Id` ranges.
    private static readonly string IdOrder = ClickHouseDialect.Instance.UuidOrder("id");

    private readonly ClickHouseClient _client;

    private ClickHouseEventStore(ClickHouseClient client) => _client = client;

    /// <summary>Migrates the schema (creating the database and tables if needed) and returns a store on it.</summary>
    public static async Task<ClickHouseEventStore> OpenAsync(ClickHouseOptions options, CancellationToken cancellationToken = default)
    {
        await ClickHouseSchema.MigrateAsync(options, cancellationToken);
        return new ClickHouseEventStore(new ClickHouseClient(options.ConnectionString));
    }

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
        });

        await _client.InsertBinaryAsync("events", ColumnNames, rows!, InsertOptionsFor(events.Count), cancellationToken);
    }

    public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(search.From, search.To, parameters, "timestamp");
        if (search.After is { } after)
        {
            // The plain `<=` lets the timestamp minmax indexes prune.
            conditions.Add($"timestamp <= {{after_ts:DateTime64(9, 'UTC')}} AND (timestamp < {{after_ts:DateTime64(9, 'UTC')}} OR {IdOrder} < {{after_id:String}})");
            // Exact, not truncated: rows stored before timestamps were truncated keep 100 ns precision.
            parameters.AddParameter("after_ts", after.Timestamp.UtcDateTime);
            parameters.AddParameter("after_id", after.Id.ToString());
        }

        if (search.Filter is not null)
        {
            var tql = SqlTranslator.Translate(search.Filter, ClickHouseDialect.Instance);
            conditions.Add(tql.Sql);
            AddParameters(parameters, tql.Parameters);
        }

        parameters.AddParameter("limit", search.Limit);
        var sql = $"SELECT {Columns} FROM events"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + $" ORDER BY timestamp DESC, {IdOrder} DESC LIMIT {{limit:UInt32}}";

        var results = new List<LogEvent>(search.Limit);
        using var kill = KillOnCancel(_client, cancellationToken, out var query);
        using var reader = await _client.ExecuteReaderAsync(sql, parameters, query, cancellationToken);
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
            });
        }

        return results;
    }

    public async Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(aggregation.From, aggregation.To, parameters, "timestamp");
        var statement = SqlTranslator.TranslateAggregate(aggregation.Query, ClickHouseDialect.Instance, "events", conditions, "{limit:UInt32}");
        AddParameters(parameters, statement.Parameters);
        parameters.AddParameter("limit", aggregation.Limit + 1);

        var columns = aggregation.Query.Columns;
        var rows = new List<object?[]>();
        using var kill = KillOnCancel(_client, cancellationToken, out var query);
        using var reader = await _client.ExecuteReaderAsync(statement.Sql, parameters, query, cancellationToken);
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
    }

    /// <inheritdoc />
    /// <remarks>The newest events via <see cref="SearchAsync"/>, so the sample costs one page.</remarks>
    public async Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
        PropertyCatalog.FromEvents(await SearchAsync(new EventSearch { Limit = sampleSize }, cancellationToken));

    /// <summary>
    /// Drops every daily partition that ends at or before its cutoff (whole days only, so no newer row goes), so a
    /// shorter limit takes effect at once, then maps the policy to each table's TTL (<c>events</c> by timestamp,
    /// <c>spans</c> by start; none when kept forever), so ClickHouse also removes expired rows on merges.
    /// </summary>
    public async Task<RetentionResult> ApplyRetentionAsync(RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var events = await DropExpiredPartitionsAsync("events", now - policy.Events, cancellationToken);
        var spans = await DropExpiredPartitionsAsync("spans", now - policy.Spans, cancellationToken);
        await SetTtlAsync("events", "timestamp", policy.Events, cancellationToken);
        await SetTtlAsync("spans", "start", policy.Spans, cancellationToken);
        return new RetentionResult(
            now - policy.Events, events.Partitions + spans.Partitions, events.Rows + spans.Rows, events.Bytes + spans.Bytes, now - policy.Spans);
    }

    // Only when it differs (ClickHouse prints the TTL as written here). A new TTL is materialized before TTL merges
    // resume: parts keep the expiry computed under the old TTL until then, and a TTL merge would drop a part whose old
    // expiry has passed even if the new limit keeps it. The tables only recalculate expiries on materialize (schema).
    private async Task SetTtlAsync(string table, string column, TimeSpan? age, CancellationToken cancellationToken)
    {
        var ttl = age switch
        {
            null => null,
            { } a when a.Ticks % TimeSpan.TicksPerDay == 0 => $"TTL toDateTime({column}) + toIntervalDay({(long)a.TotalDays})",
            { } a => $"TTL toDateTime({column}) + toIntervalSecond({(long)a.TotalSeconds})",
        };
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", table);
        string current;
        using (var reader = await _client.ExecuteReaderAsync(
            "SELECT create_table_query FROM system.tables WHERE database = currentDatabase() AND name = {table:String}",
            parameters, null, cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            current = reader.GetString(0);
        }

        var alter = ttl is null
            ? current.Contains(" TTL ", StringComparison.Ordinal) ? "REMOVE TTL" : null
            : current.Contains(ttl + " ", StringComparison.Ordinal) || current.EndsWith(ttl, StringComparison.Ordinal) ? null : "MODIFY " + ttl;
        if (alter is null)
        {
            return;
        }

        // Not cancelled midway: merges must neither stay paused nor resume before the expiries are recalculated.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await _client.ExecuteNonQueryAsync($"SYSTEM STOP TTL MERGES {table}", null, null, CancellationToken.None);
            await _client.ExecuteNonQueryAsync($"ALTER TABLE {table} {alter} SETTINGS mutations_sync = 1", null, null, CancellationToken.None);
        }
        finally
        {
            await _client.ExecuteNonQueryAsync($"SYSTEM START TTL MERGES {table}", null, null, CancellationToken.None);
        }
    }

    private async Task<(int Partitions, long Rows, long Bytes)> DropExpiredPartitionsAsync(
        string table, DateTimeOffset? cutoff, CancellationToken cancellationToken)
    {
        if (cutoff is null)
        {
            return (0, 0, 0);
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", table);
        parameters.AddParameter("cutoff", cutoff.Value.UtcDateTime);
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
    public async Task<(long Rows, long Bytes)> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        using var reader = await _client.ExecuteReaderAsync(
            "SELECT sum(rows), sum(bytes_on_disk) FROM system.parts WHERE database = currentDatabase() AND table = 'events' AND active",
            null, null, cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture));
    }

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// Gives a read its own query id (<paramref name="options"/>). If <paramref name="cancellationToken"/> cancels
    /// before the returned registration is disposed, the server is told to stop the query: dropping the HTTP request
    /// alone leaves it running.
    /// </summary>
    internal static CancellationTokenRegistration KillOnCancel(ClickHouseClient client, CancellationToken cancellationToken, out QueryOptions options)
    {
        var id = Guid.NewGuid().ToString();
        options = new QueryOptions { QueryId = id };
        return cancellationToken.Register(() => _ = KillAsync(client, id));
    }

    private static async Task KillAsync(ClickHouseClient client, string queryId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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
            conditions.Add($"{column} >= {{from:DateTime64(9, 'UTC')}}");
            parameters.AddParameter("from", Microseconds(from.Value));
        }

        if (to is not null)
        {
            conditions.Add($"{column} < {{to:DateTime64(9, 'UTC')}}");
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
