using System.Buffers.Binary;
using DuckDB.NET.Data;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Parquet files joined into one (<see cref="ParquetConcat"/>), the way a profile segment is written a row group at a time,
/// and how those groups are planned (<see cref="DuckDbEventStore.ProfileRowGroupPlanner"/>), #312. The segments written so
/// are in ProfileFrameIdsTests.
/// </summary>
public sealed class ParquetConcatTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _path = Directory.CreateTempSubdirectory("telltail-concat-").FullName;

    private readonly DuckDBConnection _duck = new("DataSource=:memory:");

    public ParquetConcatTests()
    {
        _duck.Open();
        Execute(
            """
            CREATE TABLE t AS SELECT i AS k, 'svc' || (i % 7) AS s, list_transform(range(i % 50), x -> (x * 7919 + i)::UBIGINT) AS stack,
                map(['a', 'b'], [i::VARCHAR, (i * 2)::VARCHAR]) AS labels, i * 1.5 AS d, CASE WHEN i % 3 = 0 THEN NULL ELSE i END AS n
            FROM range(10000) r(i)
            """);
    }

    public void Dispose()
    {
        _duck.Dispose();
        Directory.Delete(_path, recursive: true);
    }

    // The footer is read into a tree and written back with only what moves changed: unchanged, it's byte for byte the same.
    [Fact]
    public void A_footer_read_and_written_back_is_unchanged()
    {
        var file = Copy("SELECT * FROM t ORDER BY k", "ROW_GROUP_SIZE 2048");
        var bytes = File.ReadAllBytes(file);
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 8));
        var footer = bytes.AsSpan(bytes.Length - 8 - length, length).ToArray();

        Assert.Equal(footer, Thrift.Write(Thrift.ReadStruct(footer)));
    }

    // Files of different sizes, each of one or more row groups (lists, maps, nulls, dictionaries and their bloom filters), are
    // read back as one: every row once, in order, each row group where it was, its statistics and bloom filters still found.
    [Fact]
    public async Task Joined_files_read_as_one_file_of_their_row_groups_in_order()
    {
        string[] parts =
        [
            Copy("SELECT * FROM t WHERE k < 3000 ORDER BY k", "ROW_GROUP_SIZE 122880"),
            Copy("SELECT * FROM t WHERE k >= 3000 AND k < 3001 ORDER BY k", "ROW_GROUP_SIZE 122880"),
            Copy("SELECT * FROM t WHERE k >= 3001 ORDER BY k", "ROW_GROUP_SIZE 2048"),
        ];
        var output = Path.Combine(_path, "joined.parquet");

        await ParquetConcat.ConcatAsync(parts, output, Ct);

        var groups = parts.SelectMany(GroupRows).ToArray();
        Assert.True(groups.Length > 3, $"The parts should hold several row groups: {string.Join(", ", groups)}.");
        Assert.Equal(groups, GroupRows(output));
        Assert.Equal(1L, Scalar($"SELECT (list(k ORDER BY file_row_number) = range(10000))::BIGINT FROM read_parquet('{output}', file_row_number = true)"));
        Assert.Equal(
            Scalar("SELECT sum(hash(k, s, stack, labels, d, n)) FROM t"),
            Scalar($"SELECT sum(hash(k, s, stack, labels, d, n)) FROM read_parquet('{output}')"));
        Assert.Equal(1_429L, Scalar($"SELECT count(*) FROM read_parquet('{output}') WHERE s = 'svc3'"));
        Assert.Equal(1L, Scalar($"SELECT count(*) FROM read_parquet('{output}') WHERE k = 9999"));
        Assert.Equal(0L, Scalar($"SELECT count(*) FROM read_parquet('{output}') WHERE s = 'none'"));
        Assert.Equal(
            1L,
            Scalar(
                $"""
                SELECT (count(*) = count(DISTINCT data_page_offset) AND bool_and(data_page_offset >= 4 AND data_page_offset < {new FileInfo(output).Length}))::BIGINT
                FROM parquet_metadata('{output}')
                """));
    }

    [Fact]
    public async Task Files_of_different_schemas_are_not_joined()
    {
        var output = Path.Combine(_path, "joined.parquet");
        await Assert.ThrowsAsync<InvalidDataException>(
            () => ParquetConcat.ConcatAsync([Copy("SELECT k, s FROM t", ""), Copy("SELECT k, d FROM t", "")], output, Ct));
    }

    [Fact]
    public async Task A_file_that_is_not_parquet_is_not_joined()
    {
        var other = Path.Combine(_path, "other.parquet");
        await File.WriteAllTextAsync(other, "not parquet at all", Ct);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => ParquetConcat.ConcatAsync([Copy("SELECT k FROM t", ""), other], Path.Combine(_path, "joined.parquet"), Ct));
    }

    // Each group as many rows as fit; a run of 2,048 rows that a default row group of its like wouldn't fit (more than 12,121
    // frames here) is dense, and no group holds rows of both dense and other runs.
    [Fact]
    public void Row_groups_hold_as_many_rows_as_fit_and_dense_runs_apart()
    {
        var planner = new DuckDbEventStore.ProfileRowGroupPlanner(727_272);
        var sparse = Run(2_048, 4);
        var dense = Run(2_048, 256);
        foreach (var run in new[] { sparse, sparse, dense, dense, sparse, Run(100, 4) })
        {
            planner.Add(run);
        }

        // 4,096 shallow rows; the dense ones, 2,840 rows (727,040 frames) and the other 1,256; then 2,148 shallow ones.
        Assert.Equal([4_096L, 6_936, 8_192, 10_340], planner.Ends());
    }

    [Fact]
    public void A_row_over_the_budget_is_a_group_of_its_own_and_no_group_holds_more_than_DuckDB_s_default_rows()
    {
        var planner = new DuckDbEventStore.ProfileRowGroupPlanner(1_000);
        planner.Add([10, 2_000, 10, 10]);
        Assert.Equal([1L, 2, 4], planner.Ends());

        var many = new DuckDbEventStore.ProfileRowGroupPlanner(1_000_000_000);
        for (var i = 0; i < 61; i++)
        {
            many.Add(Run(2_048, 1));
        }

        Assert.Equal([122_880L, 124_928], many.Ends());
    }

    private static long[] Run(int rows, long frames) => [.. Enumerable.Repeat(frames, rows)];

    private string Copy(string query, string options)
    {
        var file = Path.Combine(_path, $"{Guid.NewGuid():N}.parquet");
        Execute($"COPY ({query}) TO '{file}' (FORMAT parquet, COMPRESSION zstd{(options == "" ? "" : ", " + options)})");
        return file;
    }

    private long[] GroupRows(string file)
    {
        using var command = _duck.CreateCommand();
        command.CommandText = $"SELECT DISTINCT row_group_id, row_group_num_rows FROM parquet_metadata('{file}') ORDER BY row_group_id";
        using var reader = command.ExecuteReader();
        var rows = new List<long>();
        while (reader.Read())
        {
            rows.Add(reader.GetInt64(1));
        }

        return [.. rows];
    }

    private object? Scalar(string sql)
    {
        using var command = _duck.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private void Execute(string sql)
    {
        using var command = _duck.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
