using System.Diagnostics;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// The embedded store stops a query by cancelling its token: DuckDB interrupts the running command (the driver's
/// cancel), and the database keeps serving. What the endpoints do on timeout or disconnect is in the conformance suite.
/// </summary>
public sealed class EmbeddedCancellationTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-cancel-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Cancelling_interrupts_a_running_query_and_the_store_keeps_serving()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        // The store's own database instance (DuckDB shares one per file), queried the way the store queries it.
        await using var connection = new DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}");
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM range(100000000000) r WHERE hash(r.range) % 7 = 3";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(300));

        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync(cancel.Token);
            await reader.ReadAsync(cancel.Token);
        });

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Stopped after {watch.Elapsed}.");
        Assert.Empty(await store.SearchAsync(new EventSearch(), Ct));
    }
}
