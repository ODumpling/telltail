using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TellTail.Alerts;
using TellTail.Alerts.Chat;
using TellTail.Alerts.Email;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.IntegrationTests;

/// <summary>
/// Alert delivery at the edges: a scheduler that stops right after a notification got out, a channel deleted while a
/// rule that picks it is saved, unsafe SMTP settings, and Teams markdown.
/// </summary>
public sealed class AlertDeliveryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Email settings that let email channels be saved; the notifier itself is replaced by a fake.</summary>
    private static Dictionary<string, string> Settings(bool scheduler = false) => new(AlertTests.Settings())
    {
        ["Alerts:Enabled"] = scheduler ? "true" : "false",
        ["Alerts:TickInterval"] = "00:00:00.100",
        ["Alerts:Email:Host"] = "127.0.0.1",
        ["Alerts:Email:From"] = "alerts@telltail.test",
    };

    private static Action<IServiceCollection> Notifier(FakeEmailNotifier fake) => services =>
    {
        services.RemoveAll<IAlertNotifier>();
        services.AddSingleton<IAlertNotifier>(fake);
    };

    private static async Task<int> CreateRule(HttpClient client, int channel, double threshold = 3)
    {
        var response = await client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold, window = "1m", interval = "10s", suppressFor = "5m", channelIds = new[] { channel } },
            Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private static async Task Errors(HttpClient client, int count, DateTimeOffset at) =>
        (await client.PostAsJsonAsync(
            "/api/ingest/json", Enumerable.Range(0, count).Select(i => new { timestamp = at.AddMilliseconds(i), level = "Error", message = "boom" }), Ct))
        .EnsureSuccessStatusCode();

    [Fact]
    public async Task A_notification_sent_as_the_scheduler_stops_is_saved_and_not_sent_again()
    {
        var fake = new FakeEmailNotifier();
        await using var server = TellTailFactory.With(Settings(), Notifier(fake));
        var client = server.CreateAuthenticatedClient();
        var channel = await AlertTests.CreateChannel(client, "Mail", "email", recipients: "ops@example.com");
        var id = await CreateRule(client, channel);
        await Errors(client, 4, T0.AddSeconds(-10));
        var runner = server.Services.GetRequiredService<AlertRunner>();

        // Leadership ends (or the server stops) the moment the notification is out.
        using var stop = new CancellationTokenSource();
        fake.AfterSend = stop.Cancel;
        Assert.True(await runner.EvaluateAsync(id, T0, stop.Token));
        fake.AfterSend = null;

        var state = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.Equal(("firing", T0), (state.GetProperty("status").GetString(), state.GetProperty("lastNotifiedAt").GetDateTimeOffset()));
        await runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(1, fake.Sent);
    }

    [Fact]
    public async Task A_webhook_that_answers_after_the_scheduler_stops_counts_as_delivered()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var server = TellTailFactory.With(new Dictionary<string, string>(Settings()) { ["Alerts:Webhook:Timeout"] = "00:00:10" });
        var client = server.CreateAuthenticatedClient();
        var hook = await AlertTests.CreateChannel(client, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateRule(client, hook);
        await Errors(client, 4, T0.AddSeconds(-10));

        // The receiver has the notification when the stop comes, and answers 6 s later (within the default webhook timeout).
        using var stop = new CancellationTokenSource();
        receiver.OnDelivery = async _ =>
        {
            await stop.CancelAsync();
            await Task.Delay(TimeSpan.FromSeconds(6), Ct);
            return null;
        };
        var runner = server.Services.GetRequiredService<AlertRunner>();
        Assert.True(await runner.EvaluateAsync(id, T0, stop.Token));
        receiver.OnDelivery = null;

        await runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Single(receiver.Deliveries);
    }

    [Fact]
    public async Task A_resolve_cut_short_by_a_stop_is_sent_again_rather_than_lost()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var server = TellTailFactory.With(Settings());
        var client = server.CreateAuthenticatedClient();
        var a = await AlertTests.CreateChannel(client, "A", "webhook", receiver.Url + "/a");
        var b = await AlertTests.CreateChannel(client, "B", "webhook", receiver.Url + "/b");
        var response = await client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "10s", suppressFor = "5m", channelIds = new[] { a, b } },
            Ct);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await Errors(client, 4, T0.AddSeconds(-10));
        var runner = server.Services.GetRequiredService<AlertRunner>();
        await runner.EvaluateAsync(id, T0, Ct);

        // Resolving: A gets it; B fails and the stop comes before its retry.
        using var stop = new CancellationTokenSource();
        var aArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.OnDelivery = async d =>
        {
            if (d.Path != "/b")
            {
                aArrived.TrySetResult();
                return null;
            }

            // Stop only once A's attempt is under way.
            await aArrived.Task.WaitAsync(Ct);
            await stop.CancelAsync();
            return HttpStatusCode.ServiceUnavailable;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.EvaluateAsync(id, T0.AddMinutes(2), stop.Token));
        receiver.OnDelivery = null;

        await runner.EvaluateAsync(id, T0.AddMinutes(2).AddSeconds(10), Ct);
        var resolves = receiver.Deliveries.Where(d => d.Json.GetProperty("status").GetString() == "resolved").Select(d => d.Path).Order();
        Assert.Equal(["/a", "/a", "/b", "/b"], resolves);
    }

    [Fact]
    public async Task A_resolve_rejected_as_the_stop_comes_is_a_failure_not_a_reason_to_resend()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var server = TellTailFactory.With(Settings());
        var client = server.CreateAuthenticatedClient();
        var a = await AlertTests.CreateChannel(client, "A", "webhook", receiver.Url + "/a");
        var b = await AlertTests.CreateChannel(client, "B", "webhook", receiver.Url + "/b");
        var response = await client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "10s", suppressFor = "5m", channelIds = new[] { a, b } },
            Ct);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await Errors(client, 4, T0.AddSeconds(-10));
        var runner = server.Services.GetRequiredService<AlertRunner>();
        await runner.EvaluateAsync(id, T0, Ct);

        // Resolving: A gets it; B rejects it for good (no retry) just as the stop comes.
        using var stop = new CancellationTokenSource();
        var aArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.OnDelivery = async d =>
        {
            if (d.Path != "/b")
            {
                aArrived.TrySetResult();
                return null;
            }

            // Stop only once A's attempt is under way.
            await aArrived.Task.WaitAsync(Ct);
            await stop.CancelAsync();
            return HttpStatusCode.BadRequest;
        };
        Assert.True(await runner.EvaluateAsync(id, T0.AddMinutes(2), stop.Token));
        receiver.OnDelivery = null;

        await runner.EvaluateAsync(id, T0.AddMinutes(2).AddSeconds(10), Ct);
        var resolves = receiver.Deliveries.Where(d => d.Json.GetProperty("status").GetString() == "resolved").Select(d => d.Path).Order();
        Assert.Equal(["/a", "/b"], resolves);
        var entry = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0];
        Assert.Equal(("resolved", "sent", "B: HTTP 400: nope 400"), (entry.GetProperty("kind").GetString(), entry.GetProperty("delivery").GetString(), entry.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task A_delivery_still_waiting_for_its_answer_holds_up_a_stop_only_briefly()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var server = TellTailFactory.With(new Dictionary<string, string>(Settings()) { ["Alerts:Webhook:Timeout"] = "00:01:00" });
        var client = server.CreateAuthenticatedClient();
        var fast = await AlertTests.CreateChannel(client, "Fast", "webhook", receiver.Url + "/fast");
        var slow = await AlertTests.CreateChannel(client, "Slow", "webhook", receiver.Url + "/slow");
        var response = await client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "10s", suppressFor = "5m", channelIds = new[] { fast, slow } },
            Ct);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await Errors(client, 4, T0.AddSeconds(-10));

        // Fast answers; slow has it when the stop comes but never answers.
        using var stop = new CancellationTokenSource();
        var release = new TaskCompletionSource();
        var fastArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.OnDelivery = async d =>
        {
            if (d.Path == "/fast")
            {
                fastArrived.TrySetResult();
            }

            if (d.Path == "/slow")
            {
                await fastArrived.Task.WaitAsync(Ct);
                await stop.CancelAsync();
                await release.Task;
            }

            return null;
        };
        try
        {
            var started = TimeProvider.System.GetTimestamp();
            Assert.True(await server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0, stop.Token));
            Assert.InRange(TimeProvider.System.GetElapsedTime(started), TimeSpan.Zero, DeliveryRetry.StopGrace + TimeSpan.FromSeconds(5));

            // Cut off, not failed: nothing is held against the slow channel.
            var state = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
            Assert.Equal(JsonValueKind.Null, state.GetProperty("notificationError").ValueKind);
        }
        finally
        {
            release.TrySetResult();
        }

        receiver.OnDelivery = null;
        await server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["/fast", "/slow", "/slow"], receiver.Deliveries.Select(d => d.Path).Order());
    }

    [Fact]
    public async Task A_stopping_server_waits_for_running_evaluations_to_save_what_they_sent()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        var fake = new FakeEmailNotifier();
        try
        {
            int id;
            await using (var server = TellTailFactory.WithDataPath(dataPath, Settings(scheduler: true), services: Notifier(fake)))
            {
                var client = server.CreateAuthenticatedClient();
                await Errors(client, 1, DateTimeOffset.UtcNow);
                var channel = await AlertTests.CreateChannel(client, "Mail", "email", recipients: "ops@example.com");

                // The delivery is still finishing when the server is told to stop.
                var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fake.AfterSend = () =>
                {
                    sending.TrySetResult();
                    Thread.Sleep(500);
                };
                id = await CreateRule(client, channel, threshold: 0);
                await sending.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            }

            Assert.Equal(1, fake.Sent);
            SqliteConnection.ClearAllPools();
            fake.AfterSend = null;
            await using var restarted = TellTailFactory.WithDataPath(dataPath, Settings(), services: Notifier(fake));
            var state = (await restarted.CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
            Assert.Equal("firing", state.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.String, state.GetProperty("lastNotifiedAt").ValueKind);

            await restarted.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, DateTimeOffset.UtcNow, Ct);
            Assert.Equal(1, fake.Sent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task Saving_a_rule_whose_channel_is_deleted_meanwhile_is_a_conflict(string method)
    {
        var race = new RaceOnSave();
        await using var server = TellTailFactory.With(
            AlertTests.Settings(), services => services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(race)));
        var client = server.CreateAuthenticatedClient();
        var kept = await AlertTests.CreateChannel(client, "Kept", "webhook", "https://hooks.example.com/kept");
        var doomed = await AlertTests.CreateChannel(client, "Doomed", "webhook", "https://hooks.example.com/doomed");
        var id = method == "PUT" ? await CreateRule(client, kept) : 0;

        race.Arm(db => db.NotificationChannels.Where(c => c.Id == doomed).ExecuteDeleteAsync(Ct));
        var rule = new { title = "Errors", query = "", @operator = ">", threshold = 1, window = "1m", interval = "10s", suppressFor = "0s", channelIds = new[] { kept, doomed } };
        var response = method == "PUT" ? await client.PutAsJsonAsync($"/api/alerts/{id}", rule, Ct) : await client.PostAsJsonAsync("/api/alerts", rule, Ct);

        Assert.Equal(1, race.Changed);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("A chosen channel no longer exists; reload and choose again.", problem.GetProperty("errors").GetProperty("channelIds")[0].GetString());
        Assert.Equal(method == "PUT" ? 1 : 0, (await client.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).GetArrayLength());
    }

    [Fact]
    public async Task Removing_a_channel_from_a_rule_while_the_channel_is_edited_is_a_conflict()
    {
        var race = new RaceOnSave();
        await using var server = TellTailFactory.With(
            AlertTests.Settings(), services => services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(race)));
        var client = server.CreateAuthenticatedClient();
        var kept = await AlertTests.CreateChannel(client, "Kept", "webhook", "https://hooks.example.com/kept");
        var moved = await AlertTests.CreateChannel(client, "Moved", "webhook", "https://hooks.example.com/moved");
        var created = await client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Errors", query = "", @operator = ">", threshold = 1, window = "1m", interval = "10s", suppressFor = "0s", channelIds = new[] { kept, moved } },
            Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        // The channel's receiver changes (bumping its links' revision) just before the rule drops it.
        race.Arm(db => db.Set<AlertRuleChannel>()
            .Where(l => l.ChannelId == moved).ExecuteUpdateAsync(set => set.SetProperty(l => l.Revision, l => l.Revision + 1), Ct));
        var response = await client.PutAsJsonAsync(
            $"/api/alerts/{id}",
            new { title = "Errors", query = "", @operator = ">", threshold = 1, window = "1m", interval = "10s", suppressFor = "0s", channelIds = new[] { kept } },
            Ct);

        Assert.Equal(1, race.Changed);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("The rule or its channels changed meanwhile; reload and try again.", problem.GetProperty("errors").GetProperty("channelIds")[0].GetString());
    }

    [Theory]
    [InlineData("None", "ops", true)]
    [InlineData("StartTls", "ops", false)]
    [InlineData("None", null, false)]
    public async Task Signing_in_to_smtp_without_tls_is_warned_about_at_startup(string security, string? userName, bool warned)
    {
        var logs = new ListLoggerProvider();
        var settings = new Dictionary<string, string>(Settings()) { ["Alerts:Email:Security"] = security };
        if (userName is not null)
        {
            settings["Alerts:Email:UserName"] = userName;
            settings["Alerts:Email:Password"] = "hunter2";
        }

        await using var server = TellTailFactory.With(settings, services => services.AddSingleton<ILoggerProvider>(logs));
        _ = server.Services;
        var warning = logs.Messages.Where(m => m.Level == LogLevel.Warning && m.Text.Contains("Alerts:Email:Security=None")).ToList();
        Assert.Equal(warned, warning.Count == 1);
        Assert.DoesNotContain(logs.Messages, m => m.Text.Contains("hunter2"));
    }

    [Theory]
    [InlineData("Errors in *checkout* and _cart_", @"Errors in \*checkout\* and \_cart\_")]
    [InlineData("a [link](https://x) ~~gone~~ `code` <b> back\\slash", @"a \[link\](https://x) \~\~gone\~\~ \`code\` \<b> back\\slash")]
    [InlineData("# Not a heading", "# Not a heading")]
    [InlineData("- not a list\n2. nor this\r  + nor this", "\\- not a list\n2\\. nor this\r  \\+ nor this")]
    [InlineData("count(*) > 3 in 1m, 1.5 - 2 + #3", @"count(\*) > 3 in 1m, 1.5 - 2 + #3")]
    public void Teams_cards_escape_markdown_from_rules(string text, string escaped) =>
        Assert.Equal(escaped, TeamsNotifier.Escape(text));

    [Fact]
    public void Teams_cards_escape_the_title_query_and_facts()
    {
        var rule = new AlertRule
        {
            Title = "*Checkout* _errors_",
            Query = "select max(Elapsed) where Path like '%_admin%'",
            Operator = AlertOperator.GreaterThan,
            Threshold = 3,
            Window = TimeSpan.FromMinutes(1),
        };
        var message = AlertMessage.From(new AlertNotification(AlertNotificationKind.Firing, rule, 4, T0, T0), null);
        var card = TeamsNotifier.Payload(message)["attachments"]![0]!["content"]!["body"]!;
        Assert.Equal(@"Firing: \*Checkout\* \_errors\_", card[0]!["text"]!.GetValue<string>());
        Assert.Equal(@"select max(Elapsed) where Path like '%\_admin%'", card[2]!["text"]!.GetValue<string>());
        Assert.Equal(@"max(Elapsed) = 4", card[1]!["facts"]![0]!["value"]!.GetValue<string>());
        Assert.Equal("[FIRING] *Checkout* _errors_: max(Elapsed) = 4 (max(Elapsed) > 3 in 1m)", TeamsNotifier.Payload(message)["summary"]!.GetValue<string>());
    }

    /// <summary>Stands in for email delivery: counts sends (always delivered) and runs <see cref="AfterSend"/> after each.</summary>
    private sealed class FakeEmailNotifier : IAlertNotifier
    {
        private int _sent;

        public int Sent => _sent;

        public Action? AfterSend { get; set; }

        public ChannelKind Kind => ChannelKind.Email;

        public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
        {
            if (message.Kind == AlertNotificationKind.Firing)
            {
                Interlocked.Increment(ref _sent);
            }

            AfterSend?.Invoke();
            return Task.FromResult(new DeliveryResult(1, null));
        }
    }

    /// <summary>
    /// Once armed, runs an action just before the next save that adds or removes a rule ↔ channel link, as if another
    /// request committed in between. The save runs in the request's write transaction (on SQLite it holds the write
    /// lock, so a second connection would only wait for it; on PostgreSQL another request can commit meanwhile), so the
    /// action runs inside that transaction: the save then meets the change exactly as it would meet a concurrent commit.
    /// </summary>
    private sealed class RaceOnSave : SaveChangesInterceptor
    {
        private Func<SqliteMetadataDbContext, Task<int>>? _action;

        /// <summary>Rows the action changed; -1 until it ran.</summary>
        public int Changed { get; private set; } = -1;

        public void Arm(Func<SqliteMetadataDbContext, Task<int>> action) => _action = action;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var context = eventData.Context!;
            if (_action is { } action && context.ChangeTracker.Entries()
                .Any(e => e.State is EntityState.Added or EntityState.Deleted && e.Metadata.GetTableName() == "AlertRuleChannels"))
            {
                _action = null;
                var transaction = context.Database.CurrentTransaction?.GetDbTransaction()
                    ?? throw new InvalidOperationException("Expected the save to run in the request's transaction.");
                var options = new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(context.Database.GetDbConnection()).Options;
                await using var other = new SqliteMetadataDbContext(options);
                await other.Database.UseTransactionAsync(transaction, cancellationToken);
                Changed = await action(other);
            }

            return result;
        }
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(ListLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                provider.Messages.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
