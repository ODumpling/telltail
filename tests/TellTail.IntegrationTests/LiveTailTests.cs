using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Data.Signals;
using TellTail.Data.Users;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Live tail: committed events are pushed to signed-in subscribers over the <c>/hubs/tail</c> hub.</summary>
public sealed class LiveTailTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Hub_requires_a_signed_in_user()
    {
        await using var factory = new TellTailFactory();
        await using var anonymous = Hub(factory, cookie: null);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => anonymous.StartAsync(Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task Viewer_receives_events_once_they_are_committed()
    {
        await using var factory = new TellTailFactory();
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct);

        var ingest = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await PostJson(ingest, "hello", "live")).StatusCode);

        var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
        Assert.Equal(["hello", "live"], batch.Events.Select(e => e.Message));
        Assert.Equal(0, batch.Dropped);
        Assert.NotEqual(Guid.Empty, batch.Events[0].Id);
    }

    [Fact]
    public async Task Tail_receives_events_already_redacted()
    {
        await using var factory = new TellTailFactory();
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct);

        var body = new StringContent("""[{"messageTemplate":"Login {User} with {Password}","User":"ada","Password":"hunter22"}]""", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", body, Ct)).StatusCode);

        var e = Assert.Single((await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct)).Events);
        Assert.Equal("Login ada with [REDACTED]", e.Message);
        Assert.Equal("[REDACTED]", e.Attributes["Password"].GetString());
    }

    [Fact]
    public async Task Filtered_tail_receives_only_matching_events()
    {
        await using var factory = new TellTailFactory();
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct, "@Message like 'keep%' or code = 7");

        var ingest = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await PostJson(ingest, "skip 1", "keep 1", "Keep 2", "skip 2")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostJson(ingest, "skip 3")).StatusCode);
        var coded = new StringContent("""[{"message":"coded","code":7},{"message":"text code","code":"7"}]""", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/api/ingest/json", coded, Ct)).StatusCode);

        var received = new List<string>();
        while (received.Count < 2)
        {
            var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
            received.AddRange(batch.Events.Select(e => e.Message));
        }

        Assert.Equal(["keep 1", "coded"], received);
        Assert.False(batches.TryRead(out _));
    }

    [Fact]
    public async Task Tail_with_signals_receives_events_matching_all_of_them_and_the_filter()
    {
        await using var factory = new TellTailFactory();
        var editor = factory.CreateAuthenticatedClient(Role.Editor);
        var errors = await SignalTests.CreateAsync(editor, "Errors", "@Level = 'Error'");
        var api = await SignalTests.CreateAsync(editor, "Api", "@Service = 'api'");
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct, "'keep'", [errors.Id, api.Id, 999_999]);

        var body = new StringContent(
            """
            [{"message":"keep 1","level":"Error","service":"api"},{"message":"keep 2","level":"Error","service":"web"},
             {"message":"keep 3","level":"Information","service":"api"},{"message":"drop","level":"Error","service":"api"},
             {"message":"keep 4","level":"Error","service":"api"}]
            """, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", body, Ct)).StatusCode);

        var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
        Assert.Equal(["keep 1", "keep 4"], batch.Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Tail_with_grouped_signals_ors_within_a_group_and_ands_across_groups()
    {
        await using var factory = new TellTailFactory();
        var editor = factory.CreateAuthenticatedClient(Role.Editor);
        var errors = await SignalTests.CreateAsync(editor, "Errors", "@Level = 'Error'", "Level");
        var warnings = await SignalTests.CreateAsync(editor, "Warnings", "@Level = 'Warning'", "level");
        var api = await SignalTests.CreateAsync(editor, "Api", "@Service = 'api'", "Service");
        var web = await SignalTests.CreateAsync(editor, "Web", "@Service = 'web'", "Service");
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct, "not 'drop'", [errors.Id, warnings.Id, api.Id, web.Id]);

        var body = new StringContent(
            """
            [{"message":"keep 1","level":"Error","service":"api"},{"message":"keep 2","level":"Warning","service":"web"},
             {"message":"info","level":"Information","service":"api"},{"message":"other","level":"Error","service":"db"},
             {"message":"drop","level":"Error","service":"api"}]
            """, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", body, Ct)).StatusCode);

        var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
        Assert.Equal(["keep 1", "keep 2"], batch.Events.Select(e => e.Message));
    }

    [Theory]
    [InlineData("@Level = ", "Invalid filter: ")]
    [InlineData("@Nope = 1", "Invalid filter: Unknown built-in property @Nope")]
    [InlineData("select count(*) group by time(1m)", "not a select or piped query")]
    [InlineData("@Level = 'Error' | stats count(*)", "not a select or piped query")]
    public async Task Invalid_filter_fails_the_tail_before_it_subscribes(string filter, string message)
    {
        await using var factory = new TellTailFactory();
        var broadcaster = factory.Services.GetRequiredService<LiveTailBroadcaster>();
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);

        var batches = await hub.StreamAsChannelAsync<LiveTailBatch>("Tail", filter, null, Ct);
        var closed = await Assert.ThrowsAsync<ChannelClosedException>(() => batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct));

        Assert.Contains(message, Assert.IsType<HubException>(closed.InnerException).Message, StringComparison.Ordinal);
        Assert.Equal(0, broadcaster.Count);
        Assert.Equal(HubConnectionState.Connected, hub.State);
    }

    [Fact]
    public async Task Signals_too_large_to_run_together_fail_the_tail_as_a_search_refuses_them()
    {
        await using var factory = new TellTailFactory();
        var editor = factory.CreateAuthenticatedClient(Role.Editor);
        var ids = new List<int>();
        for (var n = 1; n <= 10; n++)
        {
            ids.Add((await SignalTests.CreateAsync(editor, $"Large {n}", SignalFilterTests.UpToTheLimit(i => $"s{n}_{i} = {i}", Signal.MaxFilterLength))).Id);
        }

        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);

        var batches = await hub.StreamAsChannelAsync<LiveTailBatch>("Tail", null, ids.ToArray(), Ct);
        var closed = await Assert.ThrowsAsync<ChannelClosedException>(() => batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct));

        Assert.Contains("too large to run together", Assert.IsType<HubException>(closed.InnerException).Message, StringComparison.Ordinal);
        Assert.Equal(HubConnectionState.Connected, hub.State);
    }

    [Fact]
    public async Task Ci_contains_lower_cases_as_the_store_does()
    {
        // A store that lower-cases Garay (Unicode 16), as ClickHouse 25.8 does; the embedded store's table doesn't.
        var mapping = CaseMapping.FromCodePoints(new Dictionary<int, string> { [0x10D50] = "\U00010D70" }, []);
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), s => s.AddSingleton<IEventQuery>(
            sp => new WithCaseMapping(sp.GetRequiredService<DuckDbEventStore>(), () => Task.FromResult(mapping))));
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct, "@Message ci_contains '\U00010D70'");

        Assert.Equal(HttpStatusCode.OK, (await PostJson(factory.CreateClient(), "skip", "Garay \U00010D50")).StatusCode);

        var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
        Assert.Equal(["Garay \U00010D50"], batch.Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Store_that_cant_say_how_it_lower_cases_fails_the_tail()
    {
        var reads = 0;
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), s => s.AddSingleton<IEventQuery>(
            sp => new WithCaseMapping(sp.GetRequiredService<DuckDbEventStore>(), () =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromException<CaseMapping>(new InvalidOperationException("Couldn't read how ClickHouse lower-cases text: Connection refused (clickhouse:8123)"));
            })));
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);

        var batches = await hub.StreamAsChannelAsync<LiveTailBatch>("Tail", "'x'", null, Ct);
        var closed = await Assert.ThrowsAsync<ChannelClosedException>(() => batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct));

        // The store's own message (which may name its server) stays in the server log.
        var message = Assert.IsType<HubException>(closed.InnerException).Message;
        Assert.Contains("Couldn't read how the event store lower-cases text", message, StringComparison.Ordinal);
        Assert.DoesNotContain("clickhouse", message, StringComparison.Ordinal);
        Assert.Equal(HubConnectionState.Connected, hub.State);

        // Filters without ci_contains don't need it, and still stream.
        await TailAsync(hub, Ct);
        var levels = await TailAsync(hub, Ct, "@Level = 'Error' or Path matches '^/api'");
        Assert.Equal(1, reads);
        var errors = new StringContent("""[{"message":"boom","level":"Error"}]""", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", errors, Ct)).StatusCode);
        var batch = await levels.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
        Assert.Equal(["boom"], batch.Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Events_that_failed_to_commit_are_not_pushed()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), s => s.AddSingleton<IEventStore>(new FailingStore("bad")));
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct);

        var ingest = factory.CreateClient();
        Assert.Equal(HttpStatusCode.InternalServerError, (await PostJson(ingest, "bad")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostJson(ingest, "good")).StatusCode);

        var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
        Assert.Equal(["good"], batch.Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Cancelling_the_stream_or_disconnecting_removes_the_subscription()
    {
        await using var factory = new TellTailFactory();
        var broadcaster = factory.Services.GetRequiredService<LiveTailBroadcaster>();
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);

        using (var stream = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            await TailAsync(hub, stream.Token);
            Assert.Equal(1, broadcaster.Count);
            await stream.CancelAsync();
            await WaitUntil(() => broadcaster.Count == 0);
        }

        await TailAsync(hub, Ct);
        Assert.Equal(1, broadcaster.Count);
        await hub.StopAsync(Ct);
        await WaitUntil(() => broadcaster.Count == 0);
    }

    [Fact]
    public async Task Disabled_user_stops_receiving()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:RecheckInterval"] = "00:00:00" });
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await TailAsync(hub, Ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };

        var admin = factory.CreateAuthenticatedClient();
        var users = await admin.GetFromJsonAsync<UserEndpoints.UserSummary[]>("/api/users", Ct);
        var viewer = users!.Single(u => u.UserName == "viewer");
        (await admin.PatchAsJsonAsync($"/api/users/{viewer.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await PostJson(factory.CreateClient(), "secret")).StatusCode);

        await closed.Task.WaitAsync(Timeout, Ct);
        var received = new List<string>();
        while (batches.TryRead(out var batch))
        {
            received.AddRange(batch.Events.Select(e => e.Message));
        }

        Assert.Empty(received);
    }

    [Fact]
    public async Task Disabled_user_is_disconnected_while_nothing_matches_the_filter()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:RecheckInterval"] = "00:00:00.200" });
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        var batches = await TailAsync(hub, Ct, "@Message = 'never sent'");

        var admin = factory.CreateAuthenticatedClient();
        var users = await admin.GetFromJsonAsync<UserEndpoints.UserSummary[]>("/api/users", Ct);
        var viewer = users!.Single(u => u.UserName == "viewer");
        (await admin.PatchAsJsonAsync($"/api/users/{viewer.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        // Nothing is sent, yet the re-check runs on time.
        await closed.Task.WaitAsync(Timeout, Ct);
        Assert.False(batches.TryRead(out _));
    }

    [Fact]
    public async Task New_stream_on_an_open_connection_rechecks_the_sign_in_once_due()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:RecheckInterval"] = "00:00:00.300" });
        await using var hub = Hub(factory, await factory.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };

        var admin = factory.CreateAuthenticatedClient();
        var users = await admin.GetFromJsonAsync<UserEndpoints.UserSummary[]>("/api/users", Ct);
        var viewer = users!.Single(u => u.UserName == "viewer");
        (await admin.PatchAsJsonAsync($"/api/users/{viewer.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
        await Task.Delay(TimeSpan.FromMilliseconds(400), Ct);

        // E.g. a new filter: the connection's sign-in is past due, so it is checked before subscribing.
        await Assert.ThrowsAnyAsync<Exception>(() => TailAsync(hub, Ct));
        await closed.Task.WaitAsync(Timeout, Ct);
    }

    [Fact]
    public async Task Browser_requests_from_another_origin_are_rejected()
    {
        await using var factory = new TellTailFactory();
        var client = factory.CreateAuthenticatedClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await Negotiate(client, "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Negotiate(client, "http://localhost")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Negotiate(client, origin: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/hubs/nope", Ct)).StatusCode);
    }

    [Fact]
    public async Task Slow_subscriber_drops_its_oldest_events_instead_of_blocking_ingest()
    {
        var broadcaster = new LiveTailBroadcaster(Options.Create(new LiveTailOptions { BufferSize = 3 }));
        using var slow = broadcaster.Subscribe("slow");

        var started = Stopwatch.GetTimestamp();
        broadcaster.OnCommitted([.. Enumerable.Range(0, 10).Select(i => Event($"e{i}"))]);
        broadcaster.OnCommitted([Event("e10")]);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));

        var batch = await slow.ReadAsync(100, Ct);
        Assert.Equal(["e8", "e9", "e10"], batch.Events.Select(e => e.Message));
        Assert.Equal(8, batch.Dropped);

        broadcaster.OnCommitted([Event("e11")]);
        var next = await slow.ReadAsync(100, Ct);
        Assert.Equal(["e11"], next.Events.Select(e => e.Message));
        Assert.Equal(0, next.Dropped);
    }

    [Fact]
    public void Subscriptions_per_connection_are_limited()
    {
        var broadcaster = new LiveTailBroadcaster(Options.Create(new LiveTailOptions()));
        var subscriptions = Enumerable.Range(0, LiveTailBroadcaster.MaxPerConnection).Select(_ => broadcaster.Subscribe("c")).ToList();

        Assert.Throws<InvalidOperationException>(() => broadcaster.Subscribe("c"));
        broadcaster.Subscribe("other").Dispose();
        subscriptions[0].Dispose();
        broadcaster.Subscribe("c").Dispose();
    }

    [Fact]
    public void Subscriptions_across_the_server_are_limited()
    {
        var broadcaster = new LiveTailBroadcaster(Options.Create(new LiveTailOptions { MaxSubscriptions = 2 }));
        using var a = broadcaster.Subscribe("a");
        var b = broadcaster.Subscribe("b");

        Assert.Throws<InvalidOperationException>(() => broadcaster.Subscribe("c"));
        b.Dispose();
        broadcaster.Subscribe("c").Dispose();
    }

    [Fact]
    public void Subscriptions_per_user_or_key_are_limited_across_connections()
    {
        var broadcaster = new LiveTailBroadcaster(Options.Create(new LiveTailOptions { MaxSubscriptionsPerClient = 2 }));
        using var first = broadcaster.Subscribe("connection 1", client: "key:7");
        var second = broadcaster.Subscribe("connection 2", client: "key:7");

        // A read key opening connection after connection can't take every slot: other clients (and sign-in off) still can.
        var error = Assert.Throws<InvalidOperationException>(() => broadcaster.Subscribe("connection 3", client: "key:7"));
        Assert.Contains("per user or API key", error.Message, StringComparison.Ordinal);
        broadcaster.Subscribe("connection 3", client: "user:ana").Dispose();
        using var open1 = broadcaster.Subscribe("connection 4");
        using var open2 = broadcaster.Subscribe("connection 5");
        using var open3 = broadcaster.Subscribe("connection 6");

        second.Dispose();
        broadcaster.Subscribe("connection 3", client: "key:7").Dispose();
    }

    [Fact]
    public async Task Hub_counts_a_clients_tails_across_its_connections()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:MaxSubscriptionsPerClient"] = "1" });
        var admin = factory.CreateAuthenticatedClient();
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = "tail", permissions = new[] { "read" } }, Ct);
        var key = (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;

        HubConnection Hub() => new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, TailHub.Path.TrimStart('/')), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(key);
            })
            .Build();

        await using var first = Hub();
        await first.StartAsync(Ct);
        await TailAsync(first, Ct);

        await using var second = Hub();
        await second.StartAsync(Ct);
        var batches = await second.StreamAsChannelAsync<LiveTailBatch>("Tail", null, null, Ct);
        var closed = await Assert.ThrowsAsync<ChannelClosedException>(() => batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct));
        Assert.Contains("per user or API key", Assert.IsType<HubException>(closed.InnerException).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Filter_runs_on_read_and_drops_count_committed_events()
    {
        var broadcaster = new LiveTailBroadcaster(Options.Create(new LiveTailOptions { BufferSize = 4 }));
        using var filtered = broadcaster.Subscribe("s", e => e.Message.StartsWith("keep", StringComparison.Ordinal));

        broadcaster.OnCommitted([Event("keep0"), Event("skip1"), Event("keep2"), Event("skip3"), Event("keep4"), Event("skip5")]);
        var batch = await filtered.ReadAsync(100, Ct);
        Assert.Equal(["keep2", "keep4"], batch.Events.Select(e => e.Message));
        Assert.Equal(2, batch.Dropped);

        // A read waits past commits with no match.
        var next = filtered.ReadAsync(100, Ct);
        broadcaster.OnCommitted([Event("skip6"), Event("skip7")]);
        await Task.Delay(50, Ct);
        Assert.False(next.IsCompleted);
        broadcaster.OnCommitted([Event("keep8")]);
        Assert.Equal(["keep8"], (await next.WaitAsync(Timeout, Ct)).Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Reads_split_and_join_committed_batches_in_order()
    {
        var broadcaster = new LiveTailBroadcaster(Options.Create(new LiveTailOptions { BufferSize = 100 }));
        using var subscription = broadcaster.Subscribe("s");
        broadcaster.OnCommitted([Event("e0"), Event("e1"), Event("e2")]);
        broadcaster.OnCommitted([Event("e3"), Event("e4")]);

        var first = await subscription.ReadAsync(2, Ct);
        var second = await subscription.ReadAsync(2, Ct);
        var third = await subscription.ReadAsync(2, Ct);

        Assert.Equal(["e0", "e1"], first.Events.Select(e => e.Message));
        Assert.Equal(["e2", "e3"], second.Events.Select(e => e.Message));
        Assert.Equal(["e4"], third.Events.Select(e => e.Message));
        Assert.All([first, second, third], batch => Assert.Equal(0, batch.Dropped));
    }

    internal static HubConnection Hub(TellTailFactory factory, string? cookie) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, TailHub.Path.TrimStart('/')), options =>
            {
                // WebSockets, as browsers use: the cookie is checked once, at the handshake.
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = factory.Server.CreateWebSocketClient();
                    client.ConfigureRequest = request =>
                    {
                        if (cookie is not null)
                        {
                            request.Headers.Cookie = cookie;
                        }
                    };
                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
                options.Headers[UserAuthentication.CsrfHeader] = "1";
                if (cookie is not null)
                {
                    options.Headers["Cookie"] = cookie;
                }
            })
            .Build();

    /// <summary>Starts a tail (with an optional TQL filter and signal ids) and waits until it is subscribed (the first, empty batch).</summary>
    internal static async Task<ChannelReader<LiveTailBatch>> TailAsync(
        HubConnection hub, CancellationToken cancellationToken, string? filter = null, int[]? signals = null)
    {
        var batches = await hub.StreamAsChannelAsync<LiveTailBatch>("Tail", filter, signals, cancellationToken);
        var first = await batches.ReadAsync(cancellationToken).AsTask().WaitAsync(Timeout, cancellationToken);
        Assert.Empty(first.Events);
        return batches;
    }

    private static Task<HttpResponseMessage> Negotiate(HttpClient client, string? origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{TailHub.Path}/negotiate?negotiateVersion=1");
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return client.SendAsync(request, Ct);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < Timeout, "Timed out waiting for the condition.");
            await Task.Delay(20, Ct);
        }
    }

    internal static Task<HttpResponseMessage> PostJson(HttpClient client, params string[] messages) =>
        client.PostAsync(
            "/api/ingest/json",
            new StringContent($"[{string.Join(",", messages.Select(m => $$"""{"message":"{{m}}"}"""))}]", Encoding.UTF8, "application/json"),
            Ct);

    private static LogEvent Event(string message) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        IngestedAt = DateTimeOffset.UtcNow,
        Id = Guid.CreateVersion7(),
        Level = "Information",
        MessageTemplate = message,
        Message = message,
        TemplateHash = 0,
    };

    /// <summary>Stores nothing; fails any batch holding an event with message <paramref name="failOn"/>.</summary>
    private sealed class FailingStore(string failOn) : IEventStore
    {
        public Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default) =>
            events.Any(e => e.Message == failOn) ? Task.FromException(new IOException("disk on fire")) : Task.CompletedTask;

        public Task<RetentionResult> ApplyRetentionAsync(
            RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(RetentionResult.Nothing);
    }

    /// <summary>The embedded store, except that it says it lower-cases text as <paramref name="caseMapping"/> does.</summary>
    private sealed class WithCaseMapping(DuckDbEventStore store, Func<Task<CaseMapping>> caseMapping) : IEventQuery
    {
        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            store.SearchAsync(search, cancellationToken);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            store.AggregateAsync(aggregation, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            store.ListPropertiesAsync(sampleSize, cancellationToken);

        public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default) => caseMapping();
    }
}
