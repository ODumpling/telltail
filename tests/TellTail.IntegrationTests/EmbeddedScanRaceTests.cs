using System.Reflection;
using DuckDB.NET.Data;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// The embedded store's reads run again when they hit DuckDB's list-scan race during an append
/// (<c>DuckDbEventStore.RetryScanRaceAsync</c>, #386), and only then. The race itself takes minutes of stress on Linux to
/// show; these throw the engine's error instead.
/// </summary>
public sealed class EmbeddedScanRaceTests
{
    // The engine's text, as DuckDB.NET reports it.
    private const string RaceMessage =
        "Data Corruption Error: Corrupted fixed-size segment: array count extends past the end of the segment";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_read_that_hits_the_race_runs_again_in_a_new_snapshot()
    {
        var attempts = 0;
        var result = await DuckDbEventStore.RetryScanRaceAsync(() =>
            ++attempts == 1 ? throw Engine(RaceMessage) : Task.FromResult("rows"), Ct);

        Assert.Equal("rows", result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task A_read_that_keeps_hitting_it_fails_with_the_engine_error()
    {
        var attempts = 0;
        var error = await Assert.ThrowsAsync<DuckDBException>(() =>
            DuckDbEventStore.RetryScanRaceAsync<string>(() => { attempts++; throw Engine(RaceMessage); }, Ct));

        Assert.Equal(RaceMessage, error.Message);
        Assert.Equal(DuckDbEventStore.ScanRaceAttempts, attempts);
    }

    [Fact]
    public async Task Other_errors_are_not_retried()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<DuckDBException>(() =>
            DuckDbEventStore.RetryScanRaceAsync<string>(() => { attempts++; throw Engine("Binder Error: Referenced column \"x\" not found"); }, Ct));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task A_cancelled_read_is_not_retried()
    {
        using var cancel = new CancellationTokenSource();
        var attempts = 0;
        await Assert.ThrowsAsync<DuckDBException>(() => DuckDbEventStore.RetryScanRaceAsync<string>(() =>
        {
            attempts++;
            cancel.Cancel();
            throw Engine(RaceMessage);
        }, cancel.Token));

        Assert.Equal(1, attempts);
    }

    // DuckDB.NET's exception constructors are internal: the driver alone raises it.
    private static DuckDBException Engine(string message) =>
        (DuckDBException)typeof(DuckDBException)
            .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)])!
            .Invoke([message]);
}
