using System.Globalization;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;

namespace TellTail.Storage.ClickHouse;

/// <summary>
/// Versioned schema migrations, applied in order on startup and recorded in <c>schema_migrations</c>. Every step is
/// idempotent (<c>IF NOT EXISTS</c>), so nodes starting together may both run one. Append new steps; never edit one.
/// </summary>
public static class ClickHouseSchema
{
    public const string MigrationsTable = "schema_migrations";

    /// <summary>Creates the database if missing, then applies the steps not yet recorded. Returns the versions applied.</summary>
    public static async Task<IReadOnlyList<int>> MigrateAsync(ClickHouseOptions options, CancellationToken cancellationToken = default)
    {
        var settings = new ClickHouseClientSettings(options.ConnectionString);
        if (!string.IsNullOrEmpty(settings.Database) && settings.Database != "default")
        {
            using var server = new ClickHouseClient(new ClickHouseClientSettings(settings) { Database = "default" });
            await server.ExecuteNonQueryAsync($"CREATE DATABASE IF NOT EXISTS {Identifier(settings.Database)}", null, null, cancellationToken);
        }

        using var client = new ClickHouseClient(settings);
        await client.ExecuteNonQueryAsync(
            $"""
            CREATE TABLE IF NOT EXISTS {MigrationsTable} (
                version    UInt32,
                applied_at DateTime64(3, 'UTC') DEFAULT now64(3)
            ) ENGINE = MergeTree ORDER BY version
            """,
            null, null, cancellationToken);

        var applied = new HashSet<int>();
        using (var reader = await client.ExecuteReaderAsync($"SELECT DISTINCT version FROM {MigrationsTable}", null, null, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                applied.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
            }
        }

        var ran = new List<int>();
        foreach (var (version, sql) in Steps(options))
        {
            if (applied.Contains(version))
            {
                continue;
            }

            await client.ExecuteNonQueryAsync(sql, null, null, cancellationToken);
            await client.ExecuteNonQueryAsync($"INSERT INTO {MigrationsTable} (version) VALUES ({version})", null, null, cancellationToken);
            ran.Add(version);
        }

        return ran;
    }

    private static IEnumerable<(int Version, string Sql)> Steps(ClickHouseOptions options)
    {
        // Events: newest-first reads sort by (timestamp, id); the key groups rows by service and level for filters.
        // Attributes are JSON text, so TQL can address any path with a bound parameter and values round-trip exactly.
        var ttl = options.TtlDays > 0 ? $"TTL toDateTime(timestamp) + INTERVAL {options.TtlDays} DAY" : "";
        yield return (1,
            $"""
            CREATE TABLE IF NOT EXISTS events (
                timestamp        DateTime64(9, 'UTC') CODEC(Delta, ZSTD),
                ingested_at      DateTime64(3, 'UTC') DEFAULT now64(3),
                id               UUID,
                level            LowCardinality(String),
                message_template String CODEC(ZSTD),
                message          String CODEC(ZSTD),
                template_hash    UInt32,
                exception        Nullable(String) CODEC(ZSTD),
                service          LowCardinality(Nullable(String)),
                environment      LowCardinality(Nullable(String)),
                trace_id         Nullable(String),
                span_id          Nullable(String),
                attributes       String CODEC(ZSTD),
                resource         Map(LowCardinality(String), String),
                api_key_id       Nullable(UInt32),
                INDEX idx_msg message TYPE ngrambf_v1(4, 65536, 3, 0) GRANULARITY 4,
                INDEX idx_trace trace_id TYPE bloom_filter GRANULARITY 4
            ) ENGINE = MergeTree
            PARTITION BY toDate(timestamp)
            ORDER BY (service, level, timestamp)
            {ttl}
            SETTINGS allow_nullable_key = 1
            """);
    }

    private static string Identifier(string name) => "`" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal) + "`";
}
