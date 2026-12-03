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
/// Event store on ClickHouse: one <c>events</c> table (MergeTree, daily partitions; see <see cref="ClickHouseSchema"/>).
/// Each batch is one bulk RowBinary insert; searches are newest-first keyset queries; retention drops whole days.
/// </summary>
public sealed class ClickHouseEventStore : IEventStore, IEventQuery, IDisposable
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

        // One INSERT for the whole batch. A batch may span any number of days (e.g. a backfill), so no partition cap.
        var options = new InsertOptions
        {
            BatchSize = events.Count,
            CustomSettings = new Dictionary<string, object> { ["max_partitions_per_insert_block"] = 0 },
        };
        await _client.InsertBinaryAsync("events", ColumnNames, rows!, options, cancellationToken);
    }

    public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(search.From, search.To, parameters);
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
        using var reader = await _client.ExecuteReaderAsync(sql, parameters, null, cancellationToken);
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
        var conditions = TimeConditions(aggregation.From, aggregation.To, parameters);
        var statement = SqlTranslator.TranslateAggregate(aggregation.Query, ClickHouseDialect.Instance, "events", conditions, "{limit:UInt32}");
        AddParameters(parameters, statement.Parameters);
        parameters.AddParameter("limit", aggregation.Limit + 1);

        var columns = aggregation.Query.Columns;
        var rows = new List<object?[]>();
        using var reader = await _client.ExecuteReaderAsync(statement.Sql, parameters, null, cancellationToken);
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
                    _ => JsonElement.Parse(reader.GetString(i)),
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
    /// Drops every daily partition that ends at or before <c>now - policy.Events</c> (whole days only, so no newer
    /// event goes). Spans aren't stored on this backend.
    /// </summary>
    public async Task<RetentionResult> ApplyRetentionAsync(RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (policy.Events is not { } age)
        {
            return RetentionResult.Nothing;
        }

        var cutoff = now - age;
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("cutoff", cutoff.UtcDateTime);
        var expired = new List<(string Id, long Rows, long Bytes)>();
        using (var reader = await _client.ExecuteReaderAsync(
            """
            SELECT partition_id, sum(rows), sum(bytes_on_disk) FROM system.parts
            WHERE database = currentDatabase() AND table = 'events' AND active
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
                throw new InvalidOperationException($"Unexpected partition id '{id}' in the events table.");
            }

            await _client.ExecuteNonQueryAsync($"ALTER TABLE events DROP PARTITION ID '{id}'", null, null, cancellationToken);
        }

        return new RetentionResult(cutoff, expired.Count, expired.Sum(p => p.Rows), expired.Sum(p => p.Bytes));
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

    private static List<string> TimeConditions(DateTimeOffset? from, DateTimeOffset? to, ClickHouseParameterCollection parameters)
    {
        var conditions = new List<string>(4);
        if (from is not null)
        {
            conditions.Add("timestamp >= {from:DateTime64(9, 'UTC')}");
            parameters.AddParameter("from", Microseconds(from.Value));
        }

        if (to is not null)
        {
            conditions.Add("timestamp < {to:DateTime64(9, 'UTC')}");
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

    // JSON has no infinity (a sum can overflow); report it as no value.
    private static double? Finite(double value) => double.IsFinite(value) ? value : null;
}
