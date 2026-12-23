using System.Globalization;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using DotNet.Testcontainers.Builders;
using TellTail.Core.Events;
using TellTail.Core.Profiles;
using TellTail.Core.Rollups;
using TellTail.Core.Traces;
using TellTail.Migration.Events;
using TellTail.Query.Rollups;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;
using Testcontainers.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// ClickHouse 25.8 running its own Keeper (one node, in the server), so a database can be <c>Replicated</c> and its tables
/// <c>ReplicatedMergeTree</c>, which number blocks and mutations per partition rather than per table (#346).
/// </summary>
public sealed class ReplicatedClickHouseBackend : ClickHouseBackend
{
    private const string Keeper =
        """
        <clickhouse>
            <keeper_server>
                <tcp_port>9181</tcp_port>
                <server_id>1</server_id>
                <log_storage_path>/var/lib/clickhouse/coordination/log</log_storage_path>
                <snapshot_storage_path>/var/lib/clickhouse/coordination/snapshots</snapshot_storage_path>
                <raft_configuration>
                    <server><id>1</id><hostname>localhost</hostname><port>9234</port></server>
                </raft_configuration>
            </keeper_server>
            <zookeeper>
                <node><host>localhost</host><port>9181</port></node>
            </zookeeper>
            <macros>
                <shard>s1</shard>
                <replica>r1</replica>
            </macros>
        </clickhouse>
        """;

    protected override ClickHouseBuilder Configure(ClickHouseBuilder builder) =>
        builder.WithResourceMapping(Encoding.UTF8.GetBytes(Keeper), FilePath.Of("/etc/clickhouse-server/config.d/keeper.xml"));

    /// <summary>Creates <paramref name="database"/> as a <c>Replicated</c> database.</summary>
    public async Task CreateReplicatedDatabaseAsync(string database, CancellationToken cancellationToken)
    {
        using var server = Client("default");
        await server.ExecuteNonQueryAsync(
            $"CREATE DATABASE {database} ENGINE = Replicated('/clickhouse/databases/{database}', '{{shard}}', '{{replica}}')", null, null, cancellationToken);
    }
}

/// <summary>
/// The event migration's cutover on <c>ReplicatedMergeTree</c> tables in a <c>Replicated</c> database (#346, #384). A
/// <c>Replicated</c> database keeps the <c>MergeTree</c> TellTail asks for as it is (25.8 and 26.11 alike), so each test
/// makes the tables replicated itself, as ClickHouse Cloud does with its shared engine. On a container of its own (with
/// Keeper), run in the <c>migrated</c> CI shard with the other migration tests.
/// </summary>
public sealed class ReplicatedEventMigrationTests(ReplicatedClickHouseBackend clickHouse) : IClassFixture<ReplicatedClickHouseBackend>, IAsyncDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-30T10:00:00Z", CultureInfo.InvariantCulture);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-migrate-").FullName;

    // What the test made in the container the class shares (the database with its Keeper metadata, the gate table).
    private readonly List<string> _drops = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_drops.Count > 0)
        {
            using var server = clickHouse.Client("default");
            foreach (var drop in _drops)
            {
                await server.ExecuteNonQueryAsync(drop, null, null, CancellationToken.None);
            }
        }

        Directory.Delete(_dataPath, recursive: true);
    }

    // A mutation begun during the cutover (as it copies the segments sealed since the backfill) on the partition of a day
    // with low block numbers: its version there (2) is below another day's highest block at the start (4), so a check
    // against the table's highest version at the start missed it. A segment of that day copied after it raises the day's
    // version past the mutation's, so the day's version and rows stay as counted when the mutation then rewrites a part
    // there (changing a span, after the day was checked) and is ended (killed: system.mutations lists it no more). The
    // cutover finds the part by its partition's own highest version at the start, and refuses.
    [Fact]
    public async Task A_mutation_ended_part_way_on_a_partition_with_low_block_numbers_refuses_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var gate = "default.gate_" + Guid.NewGuid().ToString("N");
        await clickHouse.CreateReplicatedDatabaseAsync(database, Ct);
        _drops.Add($"DROP DATABASE IF EXISTS {database} SYNC");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var (high, low) = (DateOnly.FromDateTime(T0.AddDays(-1).UtcDateTime), DateOnly.FromDateTime(T0.UtcDateTime));
        SegmentInfo lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            // Five segments of the day before, two of the day; and a profile segment whose frames file is lost.
            foreach (var (span, at) in Enumerable.Range(0, 5).Select(i => ($"h{i}", T0.AddDays(-1).AddMinutes(i))).Append(("s0", T0)).Append(("s1", T0.AddMinutes(1))))
            {
                await store.AppendAsync([Plain(span, at)], Ct);
                await store.SealSpansAsync(Ct);
            }

            await store.AppendAsync([Profile(1, ["main", "lost"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);

        // The spans table (empty yet) made replicated, its parts kept apart and a failing part's mutation retried at once.
        var create = (string)(await ch.ExecuteScalarAsync(
            "SELECT create_table_query FROM system.tables WHERE database = currentDatabase() AND name = 'spans'", null, null, Ct))!;
        Assert.Contains("ENGINE = MergeTree", create);
        await ch.ExecuteNonQueryAsync("DROP TABLE spans SYNC", null, null, Ct);
        await ch.ExecuteNonQueryAsync(create.Replace("ENGINE = MergeTree", "ENGINE = ReplicatedMergeTree", StringComparison.Ordinal), null, null, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE spans MODIFY SETTING max_bytes_to_merge_at_max_space_in_pool = 1, max_postpone_time_for_failed_mutations_ms = 0", null, null, Ct);

        migration.UnknownFrames = UnknownFrameNames.Placeholder;
        Assert.Equal(8, await migration.BackfillAsync(cancellationToken: Ct));
        migration.UnknownFrames = UnknownFrameNames.Fail;

        // Blocks numbered per partition: the day before's 0 to 4, the day's 0 and 1.
        const string Highest = "SELECT max(greatest(max_block_number, toInt64(data_version))) FROM system.parts WHERE database = currentDatabase() AND table = 'spans' AND active";
        Assert.Equal((4L, 1L), (await Count(ch, $"{Highest} AND partition_id = '{high:yyyyMMdd}'"), await Count(ch, $"{Highest} AND partition_id = '{low:yyyyMMdd}'")));

        // The profile sample lost in ClickHouse, so the cutover's check stages its segment again (looking up its names).
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 1 SETTINGS mutations_sync = 1", null, null, Ct);

        // Sealed since the backfill: one segment of each day, the day before's copied first.
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("h5", T0.AddDays(-1).AddMinutes(5))], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s2", T0.AddMinutes(2))], Ct);
            await store.SealSpansAsync(Ct);
        }

        // The mutation: of the day only; s0's part fails throughout, s1's once the gate opens.
        _drops.Insert(0, $"DROP TABLE IF EXISTS {gate} SYNC");
        await ch.ExecuteNonQueryAsync($"CREATE TABLE {gate} (open UInt8) ENGINE = Memory", null, null, Ct);
        var moved = 0;
        migration.Moved = _ =>
        {
            if (Interlocked.Exchange(ref moved, 1) == 0)
            {
                ch.ExecuteNonQueryAsync(
                    $"""
                    ALTER TABLE spans UPDATE name = multiIf(span_id = 's0', toString(throwIf(1, 'held')),
                        span_id = 's1', concat('changed', toString(throwIf((SELECT count() FROM {gate}) = 0, 'gated'))), name)
                    IN PARTITION ID '{low:yyyyMMdd}' WHERE 1 SETTINGS allow_nondeterministic_mutations = 1
                    """,
                    null, null, Ct).GetAwaiter().GetResult();
            }
        };

        var killed = 0;
        migration.HotFrameNames = async (ids, ct) =>
        {
            if (Interlocked.Exchange(ref killed, 1) == 0)
            {
                await ch.ExecuteNonQueryAsync($"INSERT INTO {gate} VALUES (1)", null, null, ct);
                await WaitUntilAsync(ch, "SELECT count() FROM spans WHERE name = 'changed0'", 1);
                await ch.ExecuteNonQueryAsync("KILL MUTATION WHERE database = currentDatabase() AND table = 'spans' AND NOT is_done SYNC", null, null, ct);
            }

            return new Dictionary<ulong, string>();
        };

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var refused = await Assert.ThrowsAsync<RetryableMigrationException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        Assert.Equal((1, 1), (moved, killed));
        Assert.Contains("ran a mutation of the spans table during the check", refused.Message);
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);

        // What a check per table missed: the rewritten part's version (the mutation's in its partition) is below the
        // table's highest at the start (the day before's 4), no mutation is listed, and the day's version is s2's block.
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.mutations WHERE database = currentDatabase() AND table = 'spans'"));
        Assert.Equal(
            (2L, 3L),
            (await Count(ch, "SELECT max(toInt64(data_version)) FROM system.parts WHERE database = currentDatabase() AND table = 'spans' AND active AND toInt64(data_version) != min_block_number"),
                await Count(ch, $"{Highest} AND partition_id = '{low:yyyyMMdd}'")));
        Assert.Equal($"{low:yyyyMMdd}_3_3_0", await ch.ExecuteScalarAsync("SELECT _part FROM spans WHERE span_id = 's2'", null, null, Ct));
    }

    // The rollup tables replicated too (#384), as an operator or a cloud service's shared engine may make them: a mutation
    // with a subquery is refused there as nondeterministic, so the cutover deletes the builds no state names (an earlier
    // run's import cut off before its state went in) by key and build, and copies the rollups.
    [Fact]
    public async Task The_cutover_copies_rollups_into_replicated_tables_and_deletes_the_builds_no_state_names()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        await clickHouse.CreateReplicatedDatabaseAsync(database, Ct);
        _drops.Add($"DROP DATABASE IF EXISTS {database} SYNC");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        const string Query = "select count(*) group by @Service";
        var shape = RollupShape.Parse(Query, TimeSpan.FromHours(1));
        var (a, b) = (Guid.Parse("00000000-0000-0000-0000-00000000000a"), Guid.Parse("00000000-0000-0000-0000-00000000000b"));
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([.. Enumerable.Range(0, 6).Select(i => Event(T0.AddMinutes(30 * i), i % 2 == 0 ? "web" : "api"))], Ct);
            await store.SealAsync(Ct);
            foreach (var key in new[] { a, b })
            {
                await store.StartRollupAsync(key, shape.Signature, T0, cancellationToken: Ct);
                await store.WriteRollupAsync(new RollupWrite(key, shape, T0, T0.AddHours(3), Advance: true), Ct);
            }
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        foreach (var table in new[] { "rollup_rows", "rollup_state", "rollup_floors" })
        {
            var create = (string)(await ch.ExecuteScalarAsync(
                $"SELECT create_table_query FROM system.tables WHERE database = currentDatabase() AND name = '{table}'", null, null, Ct))!;
            Assert.Contains("ENGINE = ReplacingMergeTree(", create);
            await ch.ExecuteNonQueryAsync($"DROP TABLE {table} SYNC", null, null, Ct);
            await ch.ExecuteNonQueryAsync(create.Replace("ENGINE = ReplacingMergeTree(", "ENGINE = ReplicatedReplacingMergeTree(", StringComparison.Ordinal), null, null, Ct);
        }

        // Builds no state names: imports an earlier run cut off before their states went in, of A and of keys the store
        // doesn't have (deleted since), more than one statement deletes.
        var (lostBuild, strayKey, strayBuild) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ch.ExecuteNonQueryAsync(
            $"""
            INSERT INTO rollup_rows (key, build, bucket, texts, numbers, vals, version) VALUES
                ('{a}', '{lostBuild}', '2026-11-30 10:00:00', ['api'], [], [1], 1), ('{strayKey}', '{strayBuild}', '2026-11-30 11:00:00', ['web'], [], [2], 1)
            """,
            null, null, Ct);
        await ch.ExecuteNonQueryAsync(
            $"""
            INSERT INTO rollup_rows (key, build, bucket, texts, numbers, vals, version)
            SELECT generateUUIDv4(number), generateUUIDv4(number), toDateTime64('2026-11-30 10:00:00', 9, 'UTC'), ['api'], [], [1], 1
            FROM numbers({ClickHouseEventStore.UnreadBuildsPerDelete + 50})
            """,
            null, null, Ct);
        await ch.ExecuteNonQueryAsync(
            $"INSERT INTO rollup_floors (key, build, floor) VALUES ('{a}', '{lostBuild}', '2026-11-30 10:00:00'), ('{strayKey}', '{strayBuild}', '2026-11-30 10:00:00')",
            null, null, Ct);
        Assert.Equal(ClickHouseEventStore.UnreadBuildsPerDelete + 52L, await Count(ch, "SELECT uniqExact(key, build) FROM rollup_rows"));

        await migration.BackfillAsync(cancellationToken: Ct);
        using (var embedded = DuckDbEventStore.Open(_dataPath))
        {
            await migration.CutOverAsync(embedded, cancellationToken: Ct);
        }

        Assert.Equal(2, migration.RollupsCopied);
        Assert.Equal(EventMigrationPhase.CutOver, EventMigrationState.Read(_dataPath)!.Phase);

        // In the replicated tables, only the builds the states name are left.
        Assert.Contains("Replicated", (string)(await ch.ExecuteScalarAsync(
            "SELECT engine FROM system.tables WHERE database = currentDatabase() AND name = 'rollup_rows'", null, null, Ct))!);
        const string Unnamed = "(key, build) NOT IN (SELECT key, build FROM rollup_state FINAL)";
        Assert.Equal(
            (2L, 0L, 0L),
            (await Count(ch, "SELECT uniqExact(key, build) FROM rollup_rows"),
                await Count(ch, $"SELECT count() FROM rollup_rows WHERE {Unnamed}"),
                await Count(ch, $"SELECT count() FROM rollup_floors WHERE {Unnamed}")));
        using var target = ClickHouseEventStore.Connect(connection);
        Assert.Equal([a, b], (await target.ListRollupsAsync(Ct)).Keys.Order());
    }

    private static LogEvent Event(DateTimeOffset at, string service) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        IngestedAt = at,
        Level = "Information",
        MessageTemplate = "e",
        Message = "e",
        TemplateHash = 1,
        Service = service,
    };

    private static Span Plain(string spanId, DateTimeOffset start) => new()
    {
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        SpanId = spanId,
        Name = $"op {spanId}",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_000,
        Status = SpanStatuses.Ok,
        IngestedAt = start,
        Service = "checkout",
        Attributes = new Dictionary<string, JsonElement> { ["k"] = JsonSerializer.SerializeToElement("v") },
    };

    private static ProfileSample Profile(long value, string[] stack) => new()
    {
        Timestamp = T0,
        EndTime = T0,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = stack,
        Value = value,
        ProfileId = "p" + value.ToString(CultureInfo.InvariantCulture),
        IngestedAt = T0,
    };

    private static async Task<long> Count(ClickHouseClient client, string sql) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, null, null, Ct), CultureInfo.InvariantCulture);

    private static async Task WaitUntilAsync(ClickHouseClient client, string count, long expected)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(30); await Count(client, count) != expected; await Task.Delay(50, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Still not {expected}: {count}");
        }
    }
}
