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
        var settings = ClickHouseConnections.Settings(options.ConnectionString);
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
        foreach (var (version, sql) in Steps())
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

    // Tables start without a TTL: each retention pass sets it from the retention policy (see ClickHouseEventStore).
    private static IEnumerable<(int Version, string Sql)> Steps()
    {
        // Events: newest-first reads sort by (timestamp, id); the key groups rows by service and level for filters.
        // Attributes are JSON text, so TQL can address any path with a bound parameter and values round-trip exactly.
        yield return (1,
            """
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
            SETTINGS allow_nullable_key = 1
            """);

        // Spans: the logical spans schema of the embedded store. Trace lists filter by start and service; a trace is
        // read by id through the bloom filter. Attributes, span events and links are JSON text.
        yield return (2,
            """
            CREATE TABLE IF NOT EXISTS spans (
                trace_id       String,
                span_id        String,
                parent_span_id Nullable(String),
                name           String CODEC(ZSTD),
                kind           LowCardinality(String),
                start          DateTime64(9, 'UTC') CODEC(Delta, ZSTD),
                duration_ns    Int64,
                status         LowCardinality(String),
                status_message Nullable(String) CODEC(ZSTD),
                attributes     String CODEC(ZSTD),
                events         String CODEC(ZSTD),
                links          String CODEC(ZSTD),
                service        LowCardinality(Nullable(String)),
                environment    LowCardinality(Nullable(String)),
                resource       Map(LowCardinality(String), String),
                ingested_at    DateTime64(6, 'UTC'),
                api_key_id     Nullable(UInt32),
                INDEX idx_trace trace_id TYPE bloom_filter(0.001) GRANULARITY 1
            ) ENGINE = MergeTree
            PARTITION BY toDate(start)
            ORDER BY (service, start)
            SETTINGS allow_nullable_key = 1, materialize_ttl_recalculate_only = 1
            """);

        // Materializing a new TTL (on a retention change) only recalculates part expiries; merges remove the rows.
        yield return (3, "ALTER TABLE events MODIFY SETTING materialize_ttl_recalculate_only = 1");

        // Metric data points: the logical metric points schema of the embedded store. A metric query reads one name's
        // points by series and time (increases come from each series' consecutive points). Histogram buckets are arrays;
        // attributes JSON text, like events'.
        yield return (4,
            """
            CREATE TABLE IF NOT EXISTS metric_points (
                timestamp     DateTime64(9, 'UTC') CODEC(Delta, ZSTD),
                start_time    DateTime64(9, 'UTC') CODEC(ZSTD),
                name          LowCardinality(String),
                description   Nullable(String) CODEC(ZSTD),
                unit          LowCardinality(Nullable(String)),
                type          LowCardinality(String),
                temporality   LowCardinality(String),
                monotonic     Bool,
                series_id     UInt64,
                value         Nullable(Float64) CODEC(ZSTD),
                hist_count    Nullable(Int64),
                hist_sum      Nullable(Float64),
                hist_min      Nullable(Float64),
                hist_max      Nullable(Float64),
                bounds        Array(Float64) CODEC(ZSTD),
                bucket_counts Array(Int64) CODEC(ZSTD),
                service       LowCardinality(Nullable(String)),
                environment   LowCardinality(Nullable(String)),
                attributes    String CODEC(ZSTD),
                resource      Map(LowCardinality(String), String),
                scope_name    LowCardinality(Nullable(String)),
                scope_version LowCardinality(Nullable(String)),
                ingested_at   DateTime64(6, 'UTC'),
                api_key_id    Nullable(UInt32)
            ) ENGINE = MergeTree
            PARTITION BY toDate(timestamp)
            ORDER BY (name, series_id, timestamp)
            SETTINGS materialize_ttl_recalculate_only = 1
            """);

        // Error groups: the fingerprint ingest gives an event with an exception or a span with status Error (null for rows
        // stored before). The bloom filters let a group's lookups (its events, a sample, alert queries) skip granules.
        yield return (5,
            """
            ALTER TABLE events
                ADD COLUMN IF NOT EXISTS error_group Nullable(String),
                ADD INDEX IF NOT EXISTS idx_error_group error_group TYPE bloom_filter GRANULARITY 4
            """);
        yield return (6,
            """
            ALTER TABLE spans
                ADD COLUMN IF NOT EXISTS error_group Nullable(String),
                ADD INDEX IF NOT EXISTS idx_error_group error_group TYPE bloom_filter GRANULARITY 4
            """);

        // Profile samples: one distinct stack of one profile per row, frames root first. A flame graph reads one service's
        // profile type over a time range and sums by stack_id; frames repeat across rows, so they are LowCardinality.
        // stack_size (ProfileSample.StackSize) lets a read pick the stacks within its budget without reading frames.
        yield return (7,
            """
            CREATE TABLE IF NOT EXISTS profile_samples (
                timestamp    DateTime64(9, 'UTC') CODEC(Delta, ZSTD),
                end_time     DateTime64(9, 'UTC') CODEC(Delta, ZSTD),
                service      LowCardinality(Nullable(String)),
                environment  LowCardinality(Nullable(String)),
                profile_type LowCardinality(String),
                unit         LowCardinality(String),
                stack_id     UInt64,
                stack        Array(LowCardinality(String)) CODEC(ZSTD),
                stack_size   UInt32 CODEC(ZSTD),
                value        Int64 CODEC(ZSTD),
                trace_id     Nullable(String),
                span_id      Nullable(String),
                labels       String CODEC(ZSTD),
                resource     Map(LowCardinality(String), String),
                profile_id   String CODEC(ZSTD),
                ingested_at  DateTime64(6, 'UTC'),
                api_key_id   Nullable(UInt32)
            ) ENGINE = MergeTree
            PARTITION BY toDate(timestamp)
            ORDER BY (profile_type, unit, service, timestamp)
            SETTINGS materialize_ttl_recalculate_only = 1, allow_nullable_key = 1
            """);

        // Log patterns: the key ingest gives every event (null for rows stored before). The bloom filter lets a pattern's
        // lookups (filter or exclude it, its trend) skip granules.
        yield return (8,
            """
            ALTER TABLE events
                ADD COLUMN IF NOT EXISTS pattern Nullable(String),
                ADD INDEX IF NOT EXISTS idx_pattern pattern TYPE bloom_filter GRANULARITY 4
            """);

        // Rollups (ClickHouseEventStore.Rollups.cs): each rollup's partial aggregates per bucket and group, keyed by the
        // rollup's data key and its build (a new one each time it is started, so a writer still at an earlier one
        // changes nothing read). A range written again (a leader failing over part-way, late events) gets a higher version:
        // its rows replace the earlier ones on merges and in reads (FINAL), and the earlier ones left (groups the range
        // no longer has) are deleted, so nothing is counted twice or kept from before.
        yield return (9,
            """
            CREATE TABLE IF NOT EXISTS rollup_rows (
                key     UUID,
                build   UUID,
                bucket  DateTime64(9, 'UTC') CODEC(Delta, ZSTD),
                texts   Array(Nullable(String)),
                numbers Array(Nullable(Float64)),
                vals    Array(Nullable(Float64)),
                version UInt64
            ) ENGINE = ReplacingMergeTree(version)
            PARTITION BY toYYYYMM(bucket)
            ORDER BY (key, build, bucket, texts, numbers)
            SETTINGS allow_nullable_key = 1
            """);

        // Each rollup's build, watermark (every bucket before it is in rollup_rows) and row layout; the latest version
        // wins (each change a higher one than the last, whatever the clock).
        yield return (10,
            """
            CREATE TABLE IF NOT EXISTS rollup_state (
                key       UUID,
                build     UUID,
                signature String,
                watermark DateTime64(9, 'UTC'),
                version   UInt64
            ) ENGINE = ReplacingMergeTree(version)
            ORDER BY key
            """);

        // Each build's floor (its buckets before it expired, or were never built): the highest wins, whatever order
        // writers insert in, so one acting on an older view (a leader failing over) never moves it back.
        yield return (11,
            """
            CREATE TABLE IF NOT EXISTS rollup_floors (
                key   UUID,
                build UUID,
                floor DateTime64(9, 'UTC')
            ) ENGINE = ReplacingMergeTree(floor)
            ORDER BY (key, build)
            """);

        // A rollup's restored mark (RollupProgress.Restored): its buckets came from an event data snapshot of the embedded
        // store, through an event migration, and no definition here has built them yet. Carried by every state row, so the
        // latest one holds it.
        yield return (12, "ALTER TABLE rollup_state ADD COLUMN IF NOT EXISTS restored Nullable(DateTime64(9, 'UTC'))");
    }

    /// <summary>Every step's version, in order: a database migrated to the latest has these in <see cref="MigrationsTable"/>.</summary>
    public static IReadOnlyList<int> Versions => [.. Steps().Select(s => s.Version)];

    private static string Identifier(string name) => "`" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal) + "`";
}
