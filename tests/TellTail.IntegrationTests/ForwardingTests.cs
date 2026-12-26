using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Logs.V1;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;
using TellTail.Ingest.Text;
using TellTail.Server;
using static TellTail.Server.ForwardingEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Event forwarding (<c>/api/forwarding/outputs</c>, <see cref="EventForwarder"/>): what is stored is forwarded as CLEF or
/// OTLP with the output's API key, through each output's filter and durable queue, with retries, splitting, a size limit,
/// restarts, and a write-only key. Requests go to a <see cref="FakeReceiver"/> in place of the network.
/// </summary>
public sealed class ForwardingTests
{
    private static readonly Dictionary<string, string> FastRetries = new()
    {
        ["Forwarding:RetryDelay"] = "00:00:00.020",
        ["Forwarding:MaxRetryDelay"] = "00:00:02",
    };

    // Property names as written (the default web options would camel-case them).
    private static readonly JsonSerializerOptions AsWritten = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Clef_outputs_get_the_stored_events_after_redaction_with_the_api_key()
    {
        var receiver = new FakeReceiver();
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Central", kind = "clef", url = "http://central.example:5341", apiKey = "fwd-key-123" });
        Assert.Equal(("http://central.example:5341/ingest/clef", true, true, "clef"), (output.Url, output.HasApiKey, output.Enabled, output.Kind));

        await IngestAsync(factory, new { messageTemplate = "Order {OrderId} placed", OrderId = 42, password = "hunter2", level = "Warning", service = "shop" });

        var request = (await WaitForEventsAsync(receiver, 1)).Single();
        Assert.Equal("http://central.example:5341/ingest/clef", request.Url.ToString());
        Assert.Equal("Bearer fwd-key-123", request.Headers["Authorization"]);
        Assert.Equal(ForwardingEncoding.ClefContentType, request.ContentType);
        var e = Assert.Single(request.Events);
        Assert.Equal(("Order 42 placed", "Order {OrderId} placed", "Warning"), (e.Message, e.MessageTemplate, e.Level));
        Assert.Equal(42, e.Attributes["OrderId"].GetInt32());
        Assert.DoesNotContain("hunter2", Encoding.UTF8.GetString(request.Body), StringComparison.Ordinal);

        var list = await admin.GetStringAsync("/api/forwarding/outputs", Ct);
        Assert.DoesNotContain("fwd-key-123", list, StringComparison.Ordinal);
        await WaitUntilAsync(async () => (await ListAsync(admin)).Outputs.Single().Status!.Sent == 1);
        var status = (await ListAsync(admin)).Outputs.Single().Status!;
        Assert.Equal((1L, 0L), (status.Sent, status.QueueEvents));
        Assert.NotNull(status.LastSuccessAt);
    }

    [Fact]
    public async Task Otlp_outputs_send_protobuf_that_otlp_ingest_reads_back_as_stored()
    {
        var receiver = new FakeReceiver();
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Collector", kind = "otlp", url = "https://collector.example:4318", apiKey = "otlp-key", apiKeyHeader = "X-Api-Key" });
        Assert.Equal("https://collector.example:4318/v1/logs", output.Url);

        const string traceId = "0af7651916cd43dd8448eb211c80319c";
        const string spanId = "b7ad6b7169203331";
        await IngestAsync(factory, new
        {
            messageTemplate = "User {UserId} failed",
            UserId = 7,
            Nested = new { A = 1.5, B = new object[] { true, "x" } },
            level = "Error",
            exception = "System.Exception: boom",
            service = "auth",
            environment = "prod",
            traceId,
            spanId,
            resource = new Dictionary<string, string> { ["host.name"] = "h1" },
        });

        var request = (await WaitForEventsAsync(receiver, 1)).Single();
        Assert.Equal(ForwardingEncoding.OtlpContentType, request.ContentType);
        Assert.Equal("otlp-key", request.Headers["X-Api-Key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        var e = Assert.Single(request.Events);
        Assert.Equal(
            ("User 7 failed", "User {UserId} failed", "Error", "System.Exception: boom", "auth", "prod", traceId, spanId),
            (e.Message, e.MessageTemplate, e.Level, e.Exception, e.Service, e.Environment, e.TraceId, e.SpanId));
        Assert.Equal(7, e.Attributes["UserId"].GetInt32());
        Assert.Equal("""{"A":1.5,"B":[true,"x"]}""", e.Attributes["Nested"].GetRawText());
        Assert.Equal("h1", e.Resource["host.name"]);
    }

    [Theory]
    [InlineData("clef")]
    [InlineData("otlp")]
    public async Task A_template_sent_alone_is_forwarded_as_one_so_the_receiver_gives_it_the_same_pattern(string kind)
    {
        var receiver = new FakeReceiver();
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Central", kind, url = "http://central.example:5341" });

        // A template without its message or properties (its message is the template), and a plain line that reads the same.
        await IngestAsync(factory, new { messageTemplate = "User {UserId} signed in" }, new { message = "Disk {Name} full" });

        var received = (await WaitForEventsAsync(receiver, 2)).SelectMany(r => r.Events).ToDictionary(e => e.Message, e => EventPatterns.Of(e));
        Assert.Equal(
            EventPatterns.Of("User {UserId} signed in", "User {UserId} signed in", explicitTemplate: true),
            received["User {UserId} signed in"]);
        Assert.True(received["User {UserId} signed in"].Templated);
        Assert.Equal(EventPatterns.Of("Disk {Name} full", "Disk {Name} full"), received["Disk {Name} full"]);
        Assert.False(received["Disk {Name} full"].Templated);
    }

    [Fact]
    public async Task An_outputs_filter_picks_events_and_events_ingest_filters_drop_are_never_forwarded()
    {
        var receiver = new FakeReceiver();
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = new[] { new { filter = "Noise = true", mode = "drop" } } }, Ct)).EnsureSuccessStatusCode();
        await CreateAsync(admin, new { name = "Errors only", kind = "clef", url = "http://errors.example", filter = "@Level = 'Error'" });

        await IngestAsync(
            factory,
            new { message = "a", level = "Error" },
            new { message = "b", level = "Information" },
            new { message = "c", level = "Error", Noise = true });
        await IngestAsync(factory, new { message = "z", level = "Error" });

        await WaitUntilAsync(() => Delivered(receiver).Contains("z"));
        Assert.Equal(["a", "z"], Delivered(receiver));
    }

    [Fact]
    public async Task Failed_requests_are_retried_with_back_off_and_Retry_After_is_honored()
    {
        var attempts = 0;
        var receiver = new FakeReceiver
        {
            Respond = _ => Interlocked.Increment(ref attempts) switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                2 => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(1)) } },
                _ => new HttpResponseMessage(HttpStatusCode.OK),
            },
        };
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Flaky", kind = "clef", url = "http://flaky.example" });

        await IngestAsync(factory, new { message = "once" });
        await WaitUntilAsync(() => Delivered(receiver).Count == 1);

        var requests = receiver.Requests;
        Assert.Equal(3, requests.Count);
        Assert.All(requests, r => Assert.Equal("once", Assert.Single(r.Events).Message));
        Assert.True(requests[1].At - requests[0].At < TimeSpan.FromSeconds(0.9), "the first retry backs off briefly");
        Assert.True(requests[2].At - requests[1].At >= TimeSpan.FromSeconds(0.9), "Retry-After is waited out");
        await WaitUntilAsync(async () => (await ListAsync(admin)).Outputs.Single().Status!.Sent == 1);
        var status = (await ListAsync(admin)).Outputs.Single().Status!;
        Assert.StartsWith("HTTP 429", status.LastError, StringComparison.Ordinal);
        Assert.Equal(1, status.Sent);
    }

    [Fact]
    public async Task A_Retry_After_of_zero_does_not_shorten_the_back_off()
    {
        var receiver = new FakeReceiver
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.Zero) } },
        };
        await using var factory = Factory(receiver, new() { ["Forwarding:RetryDelay"] = "00:00:00.200", ["Forwarding:MaxRetryDelay"] = "00:00:05" });
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Busy", kind = "clef", url = "http://busy.example" });

        await IngestAsync(factory, new { message = "waits" });
        await WaitUntilAsync(() => receiver.Requests.Count > 0);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);

        // Back-off from 0.1–0.2 s, doubling: a handful of requests in 1.5 s, not a request per loop.
        var requests = receiver.Requests;
        Assert.InRange(requests.Count, 2, 8);
        Assert.All(requests.Zip(requests.Skip(1)), pair => Assert.True(pair.Second.At - pair.First.At >= TimeSpan.FromMilliseconds(90)));
    }

    [Fact]
    public async Task Saving_an_output_while_a_request_is_under_way_skips_the_back_off_after_it()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new FakeReceiver
        {
            RespondAsync = async r =>
            {
                if (r.Url.Host != "old.example")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                arrived.TrySetResult();
                await release.Task;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            },
        };

        // A back-off far longer than the wait below.
        await using var factory = Factory(receiver, new() { ["Forwarding:RetryDelay"] = "00:02:00", ["Forwarding:MaxRetryDelay"] = "00:05:00" });
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Moving", kind = "clef", url = "http://old.example" });
        await IngestAsync(factory, new { message = "moved" });
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var saved = await admin.PutAsJsonAsync($"/api/forwarding/outputs/{output.Id}", new { name = "Moving", kind = "clef", url = "http://new.example" }, Ct);
        saved.EnsureSuccessStatusCode();
        release.SetResult();

        await WaitUntilAsync(() => Delivered(receiver).Contains("moved"));
        Assert.Equal(["old.example", "new.example"], receiver.Requests.Select(r => r.Url.Host));
    }

    [Fact]
    public async Task A_deleted_outputs_queue_still_in_use_is_deleted_at_a_later_refresh()
    {
        var receiver = new FakeReceiver { Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Gone", kind = "clef", url = "http://gone.example" });
        await IngestAsync(factory, new { message = "queued" });
        await WaitUntilAsync(async () => (await ListAsync(admin)).Outputs.Single().Status!.QueueEvents == 1);

        var queue = Path.Combine(factory.DataPath, "forwarding", output.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var held = new FileStream(Path.Combine(queue, "held"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        try
        {
            (await admin.DeleteAsync($"/api/forwarding/outputs/{output.Id}", Ct)).EnsureSuccessStatusCode();
            if (OperatingSystem.IsWindows())
            {
                // An open file can't be deleted on Windows (elsewhere the folder is already gone).
                Assert.True(Directory.Exists(queue));
            }
        }
        finally
        {
            await held.DisposeAsync();
        }

        // Any later refresh deletes it; a change on this node refreshes at once.
        await CreateAsync(admin, new { name = "Other", kind = "clef", url = "http://other.example" });
        Assert.False(Directory.Exists(queue));
    }

    [Fact]
    public async Task Requests_too_large_are_split_and_a_single_event_the_receiver_refuses_is_dropped()
    {
        var receiver = new FakeReceiver
        {
            Respond = r => r.Events.Count > 2 || r.Events.Any(e => e.Message == "huge")
                ? new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Small", kind = "clef", url = "http://small.example" });

        await IngestAsync(factory, [.. Enumerable.Range(1, 5).Select(i => new { message = $"e{i}" })]);
        await WaitUntilAsync(() => Delivered(receiver).Count == 5);
        Assert.All(receiver.Requests.Where(r => r.Status == 200), r => Assert.InRange(r.Events.Count, 1, 2));
        Assert.Equal(["e1", "e2", "e3", "e4", "e5"], Delivered(receiver));

        await IngestAsync(factory, new { message = "huge" });
        await IngestAsync(factory, new { message = "after" });
        await WaitUntilAsync(() => Delivered(receiver).Contains("after"));
        Assert.DoesNotContain("huge", Delivered(receiver));
        Assert.Equal(1, (await ListAsync(admin)).Outputs.Single().Status!.Dropped);
    }

    [Fact]
    public async Task Queued_events_are_delivered_after_a_restart()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        try
        {
            var down = new FakeReceiver { Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };
            await using (var first = TellTailFactory.WithDataPath(dataPath, FastRetries, services: Receive(down)))
            {
                var admin = first.CreateAuthenticatedClient();
                await CreateAsync(admin, new { name = "Later", kind = "clef", url = "http://later.example" });
                await IngestAsync(first, new { message = "q1" }, new { message = "q2" });
                await IngestAsync(first, new { message = "q3" });
                await WaitUntilAsync(async () => (await ListAsync(admin)).Outputs.Single().Status!.QueueEvents == 3);
                Assert.Empty(Delivered(down));
            }

            SqliteConnection.ClearAllPools();
            var up = new FakeReceiver();
            await using (var second = TellTailFactory.WithDataPath(dataPath, FastRetries, services: Receive(up)))
            {
                _ = second.Services;
                await WaitUntilAsync(() => Delivered(up).Count == 3);
                Assert.Equal(["q1", "q2", "q3"], Delivered(up));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(dataPath, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Over_the_queue_size_limit_the_oldest_events_are_dropped_and_counted()
    {
        var up = false;
        var receiver = new FakeReceiver { Respond = _ => new HttpResponseMessage(Volatile.Read(ref up) ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable) };
        await using var factory = Factory(receiver, new() { ["Forwarding:MaxQueueBytes"] = "1048576" });
        var dropped = new ConcurrentDictionary<string, long>();
        using var listener = Listen(factory, "telltail.forwarding.events.dropped", (value, tags) =>
            dropped.AddOrUpdate((string)tags["reason"]!, value, (_, total) => total + value));
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Bounded", kind = "clef", url = "http://bounded.example" });

        var padding = new string('x', 10_000);
        for (var request = 0; request < 10; request++)
        {
            await IngestAsync(factory, [.. Enumerable.Range(request * 20, 20).Select(i => new { message = $"m{i}", Padding = padding })]);
        }

        OutputStatus status = null!;
        await WaitUntilAsync(async () =>
        {
            status = (await ListAsync(admin)).Outputs.Single().Status!;
            return status.Dropped > 0 && status.Dropped + status.QueueEvents == 200;
        });
        Assert.InRange(status.QueueBytes, 1, 1_048_576);
        Assert.Equal(status.Dropped, dropped["queue_full"]);

        Volatile.Write(ref up, true);
        await WaitUntilAsync(() => Delivered(receiver).Count == status.QueueEvents);
        Assert.Contains("m199", Delivered(receiver));
        Assert.DoesNotContain("m0", Delivered(receiver));
    }

    [Fact]
    public async Task Disabled_outputs_queue_nothing_and_deleting_an_output_deletes_its_queue()
    {
        var up = true;
        var receiver = new FakeReceiver { Respond = _ => new HttpResponseMessage(Volatile.Read(ref up) ? HttpStatusCode.OK : HttpStatusCode.BadGateway) };
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Paused", kind = "clef", url = "http://paused.example", enabled = false });

        // Handed to the forwarder (acked before that) while the output is off, so it is never queued.
        await factory.IngestJsonAsync(factory.CreateClient(), new[] { new { message = "before" } }, AsWritten);
        Assert.Equal(0, (await ListAsync(admin)).Outputs.Single().Status!.QueueEvents);

        var enabled = await admin.PutAsJsonAsync($"/api/forwarding/outputs/{output.Id}", new { name = "Paused", kind = "clef", url = output.Url, enabled = true }, Ct);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        await IngestAsync(factory, new { message = "after" });
        await WaitUntilAsync(() => Delivered(receiver).Count == 1);
        Assert.Equal(["after"], Delivered(receiver));

        Volatile.Write(ref up, false);
        await IngestAsync(factory, new { message = "stuck" });
        await WaitUntilAsync(async () => (await ListAsync(admin)).Outputs.Single().Status!.QueueEvents == 1);
        var queue = Path.Combine(factory.DataPath, "forwarding", output.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(Directory.Exists(queue));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/forwarding/outputs/{output.Id}", Ct)).StatusCode);
        Assert.False(Directory.Exists(queue));
        Assert.Empty((await ListAsync(admin)).Outputs);
        await using var scope = factory.Services.CreateAsyncScope();
        var entry = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries
            .SingleAsync(a => a.Action == AuditActions.ForwardingDelete, Ct);
        Assert.Equal(("Paused", "1 event still queued on this node discarded"), (entry.TargetName, entry.Details));
    }

    [Fact]
    public async Task The_api_key_is_write_only_kept_when_left_out_and_removed_when_empty()
    {
        var receiver = new FakeReceiver();
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Keyed", kind = "clef", url = "http://keyed.example", apiKey = "k-one" });

        var renamed = await admin.PutAsJsonAsync($"/api/forwarding/outputs/{output.Id}", new { name = "Keyed 2", kind = "clef", url = output.Url }, Ct);
        Assert.True((await renamed.Content.ReadFromJsonAsync<OutputDto>(Ct))!.HasApiKey);
        await IngestAsync(factory, new { message = "with key" });
        await WaitUntilAsync(() => Delivered(receiver).Count == 1);
        Assert.Equal("Bearer k-one", receiver.Requests[^1].Headers["Authorization"]);

        var cleared = await admin.PutAsJsonAsync($"/api/forwarding/outputs/{output.Id}", new { name = "Keyed 2", kind = "clef", url = output.Url, apiKey = "" }, Ct);
        Assert.False((await cleared.Content.ReadFromJsonAsync<OutputDto>(Ct))!.HasApiKey);
        await IngestAsync(factory, new { message = "without key" });
        await WaitUntilAsync(() => Delivered(receiver).Count == 2);
        Assert.False(receiver.Requests[^1].Headers.ContainsKey("Authorization"));

        // A key with a scheme goes in Authorization as given.
        await admin.PutAsJsonAsync($"/api/forwarding/outputs/{output.Id}", new { name = "Keyed 2", kind = "clef", url = output.Url, apiKey = "Basic dXNlcjpwYXNz" }, Ct);
        await IngestAsync(factory, new { message = "basic" });
        await WaitUntilAsync(() => Delivered(receiver).Count == 3);
        Assert.Equal("Basic dXNlcjpwYXNz", receiver.Requests[^1].Headers["Authorization"]);
        Assert.DoesNotContain("dXNlcjpwYXNz", await admin.GetStringAsync("/api/forwarding/outputs", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_sends_one_event_and_reports_failures()
    {
        var up = true;
        var receiver = new FakeReceiver { Respond = _ => new HttpResponseMessage(Volatile.Read(ref up) ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable) };
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Probe", kind = "otlp", url = "http://probe.example/custom/logs", enabled = false, filter = "@Level = 'Fatal'" });
        Assert.Equal("http://probe.example/custom/logs", output.Url);

        var sent = await (await admin.PostAsync($"/api/forwarding/outputs/{output.Id}/test", null, Ct)).Content.ReadFromJsonAsync<OutputTestDto>(Ct);
        Assert.Equal(new OutputTestDto(true, null), sent);
        var test = Assert.Single(Assert.Single(receiver.Requests).Events);
        Assert.Equal("Test event from TellTail forwarding output Probe", test.Message);

        Volatile.Write(ref up, false);
        var failed = await (await admin.PostAsync($"/api/forwarding/outputs/{output.Id}/test", null, Ct)).Content.ReadFromJsonAsync<OutputTestDto>(Ct);
        Assert.Equal(new OutputTestDto(false, "HTTP 503 Service Unavailable"), failed);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/forwarding/outputs/999/test", null, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_stored_filter_that_no_longer_compiles_forwards_nothing()
    {
        var receiver = new FakeReceiver();
        await using var factory = Factory(receiver);
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Broken", kind = "clef", url = "http://broken.example", filter = "@Level = 'Error'" });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            await db.ForwardingOutputs.Where(o => o.Id == output.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Filter, "select count(*)"), Ct);
        }

        await factory.Services.GetRequiredService<EventForwarder>().ReloadAsync(Ct);
        await IngestAsync(factory, new { message = "anything", level = "Error" });

        OutputStatus status = null!;
        await WaitUntilAsync(async () => (status = (await ListAsync(admin)).Outputs.Single().Status!).Dropped == 1);
        Assert.True(status.FilterInvalid);
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public async Task Outputs_are_validated()
    {
        await using var factory = Factory(new FakeReceiver());
        var admin = factory.CreateAuthenticatedClient();

        var invalid = await admin.PostAsJsonAsync(
            "/api/forwarding/outputs", new { name = " ", kind = "syslog", url = "ftp://x.example", apiKeyHeader = "Content-Type", filter = "@Level =" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.Equal(["apiKeyHeader", "filter", "kind", "name", "url"], errors.EnumerateObject().Select(p => p.Name).Order());

        Assert.Equal("url", await ErrorField(new { name = "a", kind = "clef", url = "http://user:pw@x.example" }));
        Assert.Equal("url", await ErrorField(new { name = "a", kind = "clef", url = "http://x.example/#frag" }));
        Assert.Equal("filter", await ErrorField(new { name = "a", kind = "clef", url = "http://x.example", filter = "select count(*)" }));
        Assert.Equal("apiKey", await ErrorField(new { name = "a", kind = "clef", url = "http://x.example", apiKey = "line\nbreak" }));
        Assert.Equal("apiKeyHeader", await ErrorField(new { name = "a", kind = "clef", url = "http://x.example", apiKeyHeader = "X Key" }));

        await CreateAsync(admin, new { name = "Central", kind = "clef", url = "http://x.example" });
        Assert.Equal("name", await ErrorField(new { name = "CENTRAL", kind = "otlp", url = "http://y.example" }));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/forwarding/outputs/999", new { name = "n", kind = "clef", url = "http://x.example" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync("/api/forwarding/outputs/999", Ct)).StatusCode);

        async Task<string> ErrorField(object body)
        {
            var response = await admin.PostAsJsonAsync("/api/forwarding/outputs", body, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject()).Name;
        }
    }

    [Fact]
    public async Task Only_admins_see_or_change_outputs()
    {
        await using var factory = Factory(new FakeReceiver());
        var admin = factory.CreateAuthenticatedClient();
        var output = await CreateAsync(admin, new { name = "Central", kind = "clef", url = "http://x.example" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/forwarding/outputs", Ct)).StatusCode);
        foreach (var role in new[] { Role.Viewer, Role.Editor })
        {
            var user = factory.CreateAuthenticatedClient(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/forwarding/outputs", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync("/api/forwarding/outputs", new { name = "x", kind = "clef", url = "http://x.example" }, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.DeleteAsync($"/api/forwarding/outputs/{output.Id}", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsync($"/api/forwarding/outputs/{output.Id}/test", null, Ct)).StatusCode);
        }
    }

    [Fact]
    public async Task Nothing_is_forwarded_when_forwarding_is_off_on_the_node()
    {
        var receiver = new FakeReceiver();
        await using var factory = Factory(receiver, new() { ["Forwarding:Enabled"] = "false" });
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Central", kind = "clef", url = "http://x.example" });
        await IngestAsync(factory, new { message = "kept here" });

        var list = await ListAsync(admin);
        Assert.False(list.Enabled);
        Assert.Null(list.Outputs.Single().Status);
        Assert.Empty(receiver.Requests);
    }

    internal static Action<IServiceCollection> Receive(FakeReceiver receiver) =>
        services => services.AddKeyedSingleton<HttpMessageHandler>(ForwardingSender.HandlerKey, receiver);

    private static TellTailFactory Factory(FakeReceiver receiver, Dictionary<string, string>? settings = null)
    {
        var all = new Dictionary<string, string>(FastRetries);
        foreach (var (key, value) in settings ?? [])
        {
            all[key] = value;
        }

        return TellTailFactory.With(all, Receive(receiver));
    }

    private static async Task<OutputDto> CreateAsync(HttpClient admin, object output)
    {
        var response = await admin.PostAsJsonAsync("/api/forwarding/outputs", output, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<OutputDto>(Ct))!;
    }

    private static async Task<ForwardingDto> ListAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<ForwardingDto>("/api/forwarding/outputs", Ct))!;

    private static async Task IngestAsync(TellTailFactory factory, params object[] events)
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/api/ingest/json", events, AsWritten, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>Messages of the events the receiver accepted, in order.</summary>
    private static List<string> Delivered(FakeReceiver receiver) =>
        [.. receiver.Requests.Where(r => r.Status is >= 200 and < 300).SelectMany(r => r.Events).Select(e => e.Message)];

    private static async Task<IReadOnlyList<FakeReceiver.Received>> WaitForEventsAsync(FakeReceiver receiver, int events)
    {
        await WaitUntilAsync(() => Delivered(receiver).Count >= events);
        return receiver.Requests;
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for forwarding.");
            await Task.Delay(25, Ct);
        }
    }

    private static MeterListener Listen(TellTailFactory factory, string name, Action<long, Dictionary<string, object?>> measured)
    {
        var meters = factory.Services.GetRequiredService<IMeterFactory>();
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Name == name)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => measured(value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        listener.Start();
        return listener;
    }

    /// <summary>
    /// Stands in for the network: records each forwarding request (and its events, read back as CLEF or OTLP ingest reads
    /// them) and answers with <see cref="Respond"/>.
    /// </summary>
    internal sealed class FakeReceiver : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Received> _requests = new();

        public sealed record Received(Uri Url, string? ContentType, IReadOnlyDictionary<string, string> Headers, byte[] Body, IReadOnlyList<LogEvent> Events, DateTimeOffset At)
        {
            public int Status { get; set; }
        }

        public Func<Received, HttpResponseMessage> Respond { get; init; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

        /// <summary>When set, answers in place of <see cref="Respond"/> (and may wait).</summary>
        public Func<Received, Task<HttpResponseMessage>>? RespondAsync { get; init; }

        public IReadOnlyList<Received> Requests => [.. _requests];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var headers = request.Headers.Concat(request.Content.Headers)
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var contentType = request.Content.Headers.ContentType?.MediaType;
            IReadOnlyList<LogEvent> events = contentType == ForwardingEncoding.OtlpContentType
                ? OtlpLogNormalizer.Normalize(ExportLogsServiceRequest.Parser.ParseFrom(body), DateTimeOffset.UtcNow).Events
                : (await ClefReader.ReadAsync(new MemoryStream(body), DateTimeOffset.UtcNow, cancellationToken)).Events;
            var received = new Received(request.RequestUri!, contentType, headers, body, events, DateTimeOffset.UtcNow);
            var response = RespondAsync is { } respond ? await respond(received) : Respond(received);
            received.Status = (int)response.StatusCode;
            _requests.Enqueue(received);
            return response;
        }
    }
}
