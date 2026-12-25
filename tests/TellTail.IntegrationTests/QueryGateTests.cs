using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary><c>Query:MaxConcurrent</c> (<see cref="QueryGate"/>): queries past it wait for a turn, within <c>Query:Timeout</c>.</summary>
public sealed class QueryGateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_query_past_the_limit_waits_for_a_turn_and_runs_when_one_comes_free()
    {
        var store = new HeldSearches();
        await using var server = Server(store, ("Query:MaxConcurrent", "1"));
        var client = server.CreateAuthenticatedClient();
        var gate = server.Services.GetRequiredService<QueryGate>();

        var first = client.GetAsync("/api/events", Ct);
        await store.Entered.WaitAsync(Ct);
        var second = client.GetAsync("/api/events?filter=level%20%3D%20%27Error%27", Ct);

        // The second waits for the first's turn: it hasn't reached the store.
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        Assert.False(second.IsCompleted);
        Assert.Equal((1, 1), (store.Searches, gate.Running));

        // Other endpoints without query limits aren't held up.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/state", Ct)).StatusCode);

        store.Release();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second).StatusCode);
        Assert.Equal((2, 0), (store.Searches, gate.Running));
    }

    [Fact]
    public async Task A_query_not_let_in_within_the_timeout_is_refused_as_busy()
    {
        var store = new HeldSearches();
        await using var server = Server(store, ("Query:MaxConcurrent", "1"), ("Query:Timeout", "00:00:01"));
        var client = server.CreateAuthenticatedClient();

        // The first holds its turn past its own timeout: the store doesn't stop.
        var first = client.GetAsync("/api/events", Ct);
        await store.Entered.WaitAsync(Ct);
        var busy = await client.PostAsJsonAsync("/api/query", new { query = "select count(*)" }, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), busy.Headers.RetryAfter?.Delta);
        var problem = await busy.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(QueryLimits.BusyCode, problem.GetProperty("code").GetString());
        Assert.Equal(1, store.Searches);

        store.Release();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        var page = await client.GetAsync("/api/events", Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [Fact]
    public async Task An_export_holds_its_turn_until_it_is_downloaded()
    {
        var store = new HeldSearches { Hold = false, Rows = 3000 };
        await using var server = Server(store, ("Query:MaxConcurrent", "1"));
        var client = server.CreateAuthenticatedClient();
        var gate = server.Services.GetRequiredService<QueryGate>();

        // Far more than the response buffers: sending it waits for the client to read.
        using var export = await client.GetAsync("/api/events/export?format=json&limit=3000", HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var query = client.GetAsync("/api/events?limit=1", Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        Assert.False(query.IsCompleted);
        Assert.Equal((1, 1), (store.Searches, gate.Running));

        var body = await export.Content.ReadAsStringAsync(Ct);
        Assert.Equal(3000, JsonDocument.Parse(body).RootElement.GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await query).StatusCode);
        Assert.Equal(0, gate.Running);
    }

    [Fact]
    public async Task A_client_that_goes_away_while_waiting_takes_no_turn()
    {
        var store = new HeldSearches();
        await using var server = Server(store, ("Query:MaxConcurrent", "1"));
        var client = server.CreateAuthenticatedClient();
        var gate = server.Services.GetRequiredService<QueryGate>();

        var first = client.GetAsync("/api/events", Ct);
        await store.Entered.WaitAsync(Ct);
        using (var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var waiting = client.GetAsync("/api/events", gone.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
            gone.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        // Its place in line is given up, not kept: once the first is done, the next query runs at once and turns all come back.
        Assert.Equal((1, 1), (store.Searches, gate.Running));
        store.Release();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal((2, 0), (store.Searches, gate.Running));
    }

    [Fact]
    public async Task Without_a_limit_nothing_waits()
    {
        var store = new HeldSearches();
        await using var server = Server(store);
        var client = server.CreateAuthenticatedClient();

        var queries = Enumerable.Range(0, 3).Select(_ => client.GetAsync("/api/events", Ct)).ToList();
        while (store.Searches < 3)
        {
            await store.Entered.WaitAsync(Ct);
            await Task.Delay(10, Ct);
        }

        Assert.Equal(0, server.Services.GetRequiredService<QueryGate>().Running);
        store.Release();
        Assert.All(await Task.WhenAll(queries), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
    }

    private static TellTailFactory Server(HeldSearches store, params (string Key, string Value)[] settings) =>
        TellTailFactory.With(
            settings.ToDictionary(s => s.Key, s => s.Value),
            services => services.ReadEventsWith(sp => store.On(sp.GetRequiredService<DuckDbEventStore>())));

    /// <summary>Holds every search until <see cref="Release"/>, whatever its cancellation, so a query keeps its turn.</summary>
    private sealed class HeldSearches
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DuckDbEventStore? _store;
        private int _searches;

        public Task Entered => _entered.Task;

        public int Searches => Volatile.Read(ref _searches);

        /// <summary>False: searches don't wait for <see cref="Release"/>.</summary>
        public bool Hold { get; init; } = true;

        /// <summary>Set: searches return this many made-up events (at most the search's limit) instead of the store's.</summary>
        public int? Rows { get; init; }

        public void Release() => _released.TrySetResult();

        public IEventQuery On(DuckDbEventStore store)
        {
            _store = store;
            return new Query(this);
        }

        private sealed class Query(HeldSearches held) : IEventQuery
        {
            public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref held._searches);
                held._entered.TrySetResult();
                if (held.Hold)
                {
                    await held._released.Task;
                }

                if (held.Rows is { } rows)
                {
                    var padding = new string('x', 200);
                    return [.. Enumerable.Range(0, Math.Min(rows, search.Limit)).Select(i => new LogEvent
                    {
                        Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(rows - i),
                        IngestedAt = DateTimeOffset.UnixEpoch,
                        Id = Guid.CreateVersion7(),
                        Level = "Information",
                        MessageTemplate = "event",
                        TemplateHash = 0,
                        Message = $"event {i} {padding}",
                    })];
                }

                return await held._store!.SearchAsync(search, CancellationToken.None);
            }

            public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
                held._store!.AggregateAsync(aggregation, cancellationToken);

            public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
                held._store!.ListPropertiesAsync(sampleSize, cancellationToken);
        }
    }
}
