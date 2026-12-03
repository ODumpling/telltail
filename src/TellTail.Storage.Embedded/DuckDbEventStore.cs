using System.Data.Common;
using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Embedded event store: the DuckDB hot table in <c>&lt;data&gt;/hot.duckdb</c>.
/// </summary>
/// <remarks>
/// Each operation opens its own connection; DuckDB.NET shares one database instance per file path.
/// A keep-alive connection held for the store's lifetime keeps that instance open between operations.
/// </remarks>
public sealed class DuckDbEventStore : IEventStore, IEventQuery, IDisposable
{
    public const string FileName = "hot.duckdb";

    // Columns in the shared logical event schema order.
    private const string Columns =
        "timestamp, ingested_at, id, level, message_template, message, template_hash, exception, " +
        "service, environment, trace_id, span_id, attributes, resource, api_key_id";

    private const string Schema =
        """
        CREATE TABLE IF NOT EXISTS events (
            timestamp        TIMESTAMPTZ NOT NULL,
            ingested_at      TIMESTAMPTZ NOT NULL,
            id               UUID NOT NULL,
            level            VARCHAR NOT NULL,
            message_template VARCHAR NOT NULL,
            message          VARCHAR NOT NULL,
            template_hash    UINTEGER NOT NULL,
            exception        VARCHAR,
            service          VARCHAR,
            environment      VARCHAR,
            trace_id         VARCHAR,
            span_id          VARCHAR,
            attributes       JSON NOT NULL,
            resource         MAP(VARCHAR, VARCHAR) NOT NULL,
            api_key_id       UINTEGER
        );
        """;

    // The appender cannot write MAP values, so batches land in a per-connection staging table
    // with the resource as parallel key/value lists, then move to `events` in one statement.
    private const string StagingSchema =
        """
        CREATE TEMP TABLE IF NOT EXISTS events_staging (
            timestamp        TIMESTAMPTZ,
            ingested_at      TIMESTAMPTZ,
            id               UUID,
            level            VARCHAR,
            message_template VARCHAR,
            message          VARCHAR,
            template_hash    UINTEGER,
            exception        VARCHAR,
            service          VARCHAR,
            environment      VARCHAR,
            trace_id         VARCHAR,
            span_id          VARCHAR,
            attributes       VARCHAR,
            resource_keys    VARCHAR[],
            resource_values  VARCHAR[],
            api_key_id       UINTEGER
        );
        """;

    private const string MoveStaged =
        $"""
        INSERT INTO events ({Columns})
        SELECT timestamp, ingested_at, id, level, message_template, message, template_hash, exception,
               service, environment, trace_id, span_id, attributes, map(resource_keys, resource_values), api_key_id
        FROM events_staging;
        DROP TABLE events_staging;
        """;

    private readonly string _connectionString;
    private readonly DuckDBConnection _keepAlive;
    private bool _disposed;

    private DuckDbEventStore(string connectionString, DuckDBConnection keepAlive)
    {
        _connectionString = connectionString;
        _keepAlive = keepAlive;
    }

    /// <summary>Opens (creating if needed) the hot database in <paramref name="dataPath"/>.</summary>
    public static DuckDbEventStore Open(string dataPath)
    {
        Directory.CreateDirectory(dataPath);
        var connectionString = new DuckDBConnectionStringBuilder { DataSource = Path.Combine(dataPath, FileName) }.ConnectionString;

        var keepAlive = new DuckDBConnection(connectionString);
        try
        {
            keepAlive.Open();
            using var command = keepAlive.CreateCommand();
            command.CommandText = Schema;
            command.ExecuteNonQuery();
        }
        catch
        {
            keepAlive.Dispose();
            throw;
        }

        return new DuckDbEventStore(connectionString, keepAlive);
    }

    public async Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, StagingSchema, cancellationToken);

        using (var appender = connection.CreateAppender("events_staging"))
        {
            foreach (var e in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                appender.CreateRow()
                    .AppendValue(e.Timestamp)
                    .AppendValue(e.IngestedAt)
                    .AppendValue(e.Id)
                    .AppendValue(e.Level)
                    .AppendValue(e.MessageTemplate)
                    .AppendValue(e.Message)
                    .AppendValue(e.TemplateHash)
                    .AppendValue(e.Exception)
                    .AppendValue(e.Service)
                    .AppendValue(e.Environment)
                    .AppendValue(e.TraceId)
                    .AppendValue(e.SpanId)
                    .AppendValue(JsonSerializer.Serialize(e.Attributes))
                    .AppendValue(e.Resource.Keys.ToList())
                    .AppendValue(e.Resource.Values.ToList())
                    .AppendValue(e.ApiKeyId)
                    .EndRow();
            }
        }

        await ExecuteAsync(connection, MoveStaged, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM events ORDER BY timestamp DESC, id DESC LIMIT $limit";
        command.Parameters.Add(new DuckDBParameter("limit", search.Limit));

        var results = new List<LogEvent>(search.Limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new LogEvent
            {
                Timestamp = reader.GetFieldValue<DateTimeOffset>(0),
                IngestedAt = reader.GetFieldValue<DateTimeOffset>(1),
                Id = reader.GetGuid(2),
                Level = reader.GetString(3),
                MessageTemplate = reader.GetString(4),
                Message = reader.GetString(5),
                TemplateHash = reader.GetFieldValue<uint>(6),
                Exception = GetNullableString(reader, 7),
                Service = GetNullableString(reader, 8),
                Environment = GetNullableString(reader, 9),
                TraceId = GetNullableString(reader, 10),
                SpanId = GetNullableString(reader, 11),
                Attributes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.GetString(12))!,
                Resource = reader.GetFieldValue<Dictionary<string, string>>(13),
                ApiKeyId = reader.IsDBNull(14) ? null : reader.GetFieldValue<uint>(14),
            });
        }

        return results;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _keepAlive.Dispose();
    }

    private async Task<DuckDBConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var connection = new DuckDBConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecuteAsync(DuckDBConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? GetNullableString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
