using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using DotNet.Testcontainers.Containers;
using TellTail.Core;
using TellTail.Core.Cluster;
using TellTail.Data;
using TellTail.Data.Inputs;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Object storage inputs (<see cref="S3Inputs"/>) on a real server with a fake bucket: which objects are read and when,
/// progress across failures, what happens to read objects, API keys and leadership. No Docker.
/// </summary>
public sealed class S3InputTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeBucket _bucket = new();
    private readonly string _run = Guid.NewGuid().ToString("N");
    private TellTailFactory? _server;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task New_objects_are_read_once_and_a_changed_object_is_read_again()
    {
        _bucket.Put("app/a.json", Lines("a1", "a2"));
        _bucket.Put("app/b.json.gz", Gzip(Lines("b1", "b2")));
        _bucket.Put("app/b.txt", Encoding.UTF8.GetBytes($"plain {_run}\n"), contentEncoding: "gzip");
        _bucket.Put("app/folder/", []);
        _bucket.Put("other/x.json", Lines("outside"));
        var server = Start(Settings(("Properties:team", "ops"), ("Compression", "Auto")));

        // b.txt says gzip but isn't: given up, the rest read.
        var events = await WaitForEventsAsync(server, 4);
        Assert.Equal(["a1", "a2", "b1", "b2"], Messages(events));
        Assert.All(events, e => Assert.Equal("ops", e.Attributes["team"].GetString()));
        Assert.Contains(events, e => e.Attributes[LineParser.FilePathAttribute].GetString() == "s3://logs/app/b.json.gz");

        _bucket.Put("app/c.json", Lines("c1"));
        Assert.Equal(["a1", "a2", "b1", "b2", "c1"], Messages(await WaitForEventsAsync(server, 5)));

        _bucket.Put("app/a.json", Lines("a1", "a2", "a3"));
        Assert.Equal(["a1", "a1", "a2", "a2", "a3", "b1", "b2", "c1"], Messages(await WaitForEventsAsync(server, 8)));

        var objects = await ObjectsAsync(server);
        Assert.Equal(["app/a.json", "app/b.json.gz", "app/b.txt", "app/c.json"], objects.Select(o => o.Key));
        Assert.All(objects, o => Assert.True(o.Completed));
        Assert.Equal([false, false, true, false], objects.Select(o => o.Unreadable));
        Assert.Equal(3, objects[0].Lines);
    }

    [Fact]
    public async Task Starting_from_now_skips_what_the_bucket_already_holds()
    {
        _bucket.Put("app/old.json", Lines("old"), lastModified: DateTimeOffset.UtcNow.AddHours(-1));
        var server = Start(Settings(("StartFrom", "Now")));
        await PollsAsync(2);

        _bucket.Put("app/new.json", Lines("new"), lastModified: DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(["new"], Messages(await WaitForEventsAsync(server, 1)));

        using var scope = server.Services.CreateScope();
        var input = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().S3Inputs.SingleAsync(Ct);
        Assert.Equal(("archive", "logs", "app/"), (input.Name, input.Bucket, input.Prefix));
        Assert.NotNull(input.Since);
    }

    [Fact]
    public async Task An_object_cut_off_part_way_is_resumed_after_the_lines_already_stored()
    {
        // Two batches' worth; the first download breaks after the first batch was stored.
        var lines = Enumerable.Range(1, S3BucketReader.BatchLines * 2).Select(i => $"line {i}").ToArray();
        var content = Lines(lines);
        _bucket.Put("app/big.json", content);
        _bucket.BreakFirstReadAfter = content.Length * 3 / 4;
        var server = Start(Settings());

        var events = await WaitForEventsAsync(server, lines.Length);
        Assert.Equal(lines.Length, events.Count);
        Assert.Equal(lines.Length, events.Select(e => e.Message).Distinct().Count());
        Assert.Equal(2, _bucket.Reads);

        // Resumed by a range request from the end of the last line stored, not downloaded again whole.
        var stored = Encoding.UTF8.GetByteCount(string.Concat(lines.Take(S3BucketReader.BatchLines).Select(m => $"{{\"message\":\"{m} {_run}\"}}\n")));
        Assert.Equal([0L, stored], _bucket.Offsets);
        var row = Assert.Single(await ObjectsAsync(server));
        Assert.Equal((lines.Length, content.Length, true, 0), (row.Lines, row.Offset, row.Completed, row.Failures));
    }

    [Fact]
    public async Task A_compressed_object_cut_off_part_way_is_read_again_skipping_the_lines_already_stored()
    {
        var lines = Enumerable.Range(1, S3BucketReader.BatchLines * 3).Select(i => $"line {i} {Guid.NewGuid():N}").ToArray();
        var content = Gzip(Lines(lines));
        _bucket.Put("app/big.json.gz", content);
        _bucket.BreakFirstReadAfter = content.Length * 3 / 4;
        var server = Start(Settings());

        var events = await WaitForEventsAsync(server, lines.Length);
        Assert.Equal(lines.Length, events.Count);
        Assert.Equal(lines.Length, events.Select(e => e.Message).Distinct().Count());
        Assert.Equal([0L, 0L], _bucket.Offsets);
        Assert.Equal(0, Assert.Single(await ObjectsAsync(server)).Offset);
    }

    [Fact]
    public async Task An_object_that_cant_be_downloaded_does_not_hold_up_newer_ones()
    {
        // Oldest first: archived (or denied), it is given up at once and the newer one read.
        _bucket.Put("app/archived.json", Lines("archived"), lastModified: DateTimeOffset.UtcNow.AddMinutes(-10));
        _bucket.Put("app/new.json", Lines("new"));
        _bucket.Fail("app/archived.json", _ => new ObjectUnreadableException("app/archived.json", "InvalidObjectState: The operation is not valid for the object's storage class"));
        var server = Start(Settings());

        Assert.Equal(["new"], Messages(await WaitForEventsAsync(server, 1)));
        await PollsAsync(2);
        Assert.Equal(1, _bucket.OpensOf("app/archived.json"));
        var archived = (await ObjectsAsync(server)).Single(o => o.Key == "app/archived.json");
        Assert.Equal((true, true, 1, null), (archived.Completed, archived.Unreadable, archived.Failures, archived.RetryAt));
        Assert.Contains("InvalidObjectState", archived.Error, StringComparison.Ordinal);
        var status = server.Services.GetRequiredService<InputStatuses>().Get("s3", "archive");
        Assert.Null(status.LastError);

        // Written again (a new ETag): read again.
        _bucket.Fail("app/archived.json", null);
        _bucket.Put("app/archived.json", Lines("restored"));
        Assert.Equal(["new", "restored"], Messages(await WaitForEventsAsync(server, 2)));
    }

    [Fact]
    public async Task A_failing_object_is_tried_again_later_while_newer_ones_are_read()
    {
        // Two failures, then the third try waits for the test: the failing state holds however slow the run (it isn't
        // timed), and never reaches MaxFailures.
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bucket.Put("app/flaky.json", Lines("flaky"), lastModified: DateTimeOffset.UtcNow.AddMinutes(-10));
        _bucket.Put("app/new.json", Lines("new"));
        _bucket.Fail("app/flaky.json", attempt => attempt <= 2 ? new IOException("The connection was reset.") : null);
        _bucket.BeforeOpen = (key, attempt) => key == "app/flaky.json" && attempt == 3 ? third.Task : Task.CompletedTask;
        var server = Start(Settings());

        Assert.Equal(["new"], Messages(await WaitForEventsAsync(server, 1)));

        // Tried again after backing off a poll interval, failing again: waiting (two intervals) for its third try.
        var flaky = await UntilAsync(async () => (await ObjectsAsync(server)).SingleOrDefault(o => o.Key == "app/flaky.json" && o.Failures == 2));
        Assert.False(flaky.Completed);
        Assert.NotNull(flaky.RetryAt);
        Assert.Contains("connection was reset", flaky.Error, StringComparison.Ordinal);
        Assert.Contains("connection was reset", Status(server).LastError, StringComparison.Ordinal);

        await Until(() => _bucket.OpensOf("app/flaky.json") == 3);
        third.SetResult();
        Assert.Equal(["flaky", "new"], Messages(await WaitForEventsAsync(server, 2)));
        flaky = (await ObjectsAsync(server)).Single(o => o.Key == "app/flaky.json");
        Assert.Equal((true, false, 0, null, null), (flaky.Completed, flaky.Unreadable, flaky.Failures, flaky.RetryAt, flaky.Error));
        Assert.Equal(3, _bucket.OpensOf("app/flaky.json"));
        await Until(() => Status(server).LastError is null);
    }

    [Fact]
    public async Task An_object_read_further_on_each_try_is_not_given_up()
    {
        // Every download breaks after about a batch and a half: each try stores one more batch, over MaxFailures tries
        // in all. Progress starts the failures in a row over, so it is read to its end.
        var batches = S3BucketReader.MaxFailures + 1;
        var lines = Enumerable.Range(1, S3BucketReader.BatchLines * batches).Select(i => $"line {i}").ToArray();
        var content = Lines(lines);
        _bucket.Put("app/far.json", content);
        _bucket.BreakEveryReadAfter = content.Length / batches * 3 / 2;
        var server = Start(Settings());

        var row = await UntilAsync(async () => (await ObjectsAsync(server)).SingleOrDefault(o => o.Completed), TimeSpan.FromSeconds(60));
        Assert.Equal((false, 0, lines.Length, null), (row.Unreadable, row.Failures, row.Lines, row.Error));
        Assert.Equal(batches, _bucket.Reads);
        Assert.Equal(lines.Length, (await WaitForEventsAsync(server, lines.Length)).Count);
    }

    [Fact]
    public async Task An_object_failing_too_often_is_given_up_until_it_changes()
    {
        _bucket.Put("app/broken.json", Lines("broken"));
        _bucket.Fail("app/broken.json", _ => new IOException("The connection was reset."));
        var server = Start(Settings());

        // Tried after 1, 2, 4 and 8 poll intervals (of 1 s).
        var broken = await UntilAsync(async () => (await ObjectsAsync(server)).SingleOrDefault(o => o.Unreadable), TimeSpan.FromSeconds(40));
        Assert.Equal((true, S3BucketReader.MaxFailures, null), (broken.Completed, broken.Failures, broken.RetryAt));
        await PollsAsync(2);
        Assert.Equal(S3BucketReader.MaxFailures, _bucket.OpensOf("app/broken.json"));
    }

    [Fact]
    public async Task An_object_over_max_object_bytes_is_read_up_to_there_and_given_up()
    {
        _bucket.Put("app/huge.json", Lines("one", "two", "three", "four"));
        var line = Encoding.UTF8.GetByteCount($"{{\"message\":\"one {_run}\"}}\n");
        var server = Start(Settings(("MaxObjectBytes", (line * 2).ToString(System.Globalization.CultureInfo.InvariantCulture))));

        Assert.Equal(["one", "two"], Messages(await WaitForEventsAsync(server, 2)));
        var row = Assert.Single(await ObjectsAsync(server));
        Assert.Equal((true, true), (row.Completed, row.Unreadable));
        Assert.Contains("MaxObjectBytes", row.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_compressed_object_of_one_endless_line_is_given_up_once_max_object_bytes_are_read()
    {
        // 256 MiB of zeros and no newline, a few hundred KB compressed: only MaxObjectBytes (1 MiB) of it is read.
        var bomb = GzipZeros(256 * 1024 * 1024);
        _bucket.Put("app/bomb.json.gz", bomb, lastModified: DateTimeOffset.UtcNow.AddMinutes(-1));
        _bucket.Put("app/next.json", Lines("next"));
        var server = Start(Settings(("MaxObjectBytes", "1048576")));

        Assert.Equal(["next"], Messages(await WaitForEventsAsync(server, 1)));
        var row = (await ObjectsAsync(server)).Single(o => o.Key == "app/bomb.json.gz");
        Assert.Equal((true, true, 0), (row.Completed, row.Unreadable, row.Lines));
        Assert.Contains("MaxObjectBytes", row.Error, StringComparison.Ordinal);
        Assert.InRange(_bucket.BytesRead("app/bomb.json.gz"), 1, bomb.Length / 4);
    }

    [Fact]
    public async Task An_object_given_up_shows_in_health_until_another_is_read()
    {
        _bucket.Put("app/bad.gz", Encoding.UTF8.GetBytes("not gzip at all"));
        var server = Start(Settings());

        await UntilAsync(async () => (await ObjectsAsync(server)).SingleOrDefault(o => o.Unreadable));
        await PollsAsync(2);
        Assert.Contains("app/bad.gz: Not gzip, or corrupt. Given up until it changes.", Status(server).LastError, StringComparison.Ordinal);
        Assert.Equal("Degraded", await (await server.CreateClient().GetAsync("/health/ready", Ct)).Content.ReadAsStringAsync(Ct));

        _bucket.Put("app/good.json", Lines("good"));
        Assert.Equal(["good"], Messages(await WaitForEventsAsync(server, 1)));
        await Until(() => Status(server).LastError is null);
    }

    [Fact]
    public async Task An_object_given_up_degrades_its_poll_though_another_is_read_after_it()
    {
        _bucket.Put("app/a.gz", Encoding.UTF8.GetBytes("not gzip at all"), lastModified: DateTimeOffset.UtcNow.AddMinutes(-1));
        _bucket.Put("app/b.json", Lines("b"));
        var server = Start(new Dictionary<string, string>());
        var status = new InputStatus("s3", "archive");
        var sink = new RecordingSink();

        // One poll (the next is an hour away): a.gz given up, then b.json read to its end.
        using var term = new CancellationTokenSource();
        var run = Reader(server, ReaderOptions(pollInterval: TimeSpan.FromHours(1)), sink, status).RunAsync(term.Token);
        await Until(() => status.LastError is not null || status.LastSuccessAt is not null);
        await term.CancelAsync();
        await run;

        Assert.Equal([1], sink.Batches.Where(b => b > 0));
        Assert.Null(status.LastSuccessAt);
        Assert.Contains("app/a.gz: Not gzip, or corrupt. Given up until it changes.", status.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_object_given_up_before_a_restart_shows_in_health_until_another_is_read()
    {
        _bucket.Put("app/bad.gz", Encoding.UTF8.GetBytes("not gzip at all"));
        var server = Start(new Dictionary<string, string>());
        await Reader(server, ReaderOptions(), new RecordingSink()).PollAsync(_bucket, Ct, Ct);
        Assert.True(Assert.Single(await ObjectsAsync(server)).Unreadable);

        // A new term (a restart or a new leader) on the same database: its first poll is degraded by it.
        var status = new InputStatus("s3", "archive");
        using var term = new CancellationTokenSource();
        var run = Reader(server, ReaderOptions(pollInterval: TimeSpan.FromMilliseconds(100)), new RecordingSink(), status).RunAsync(term.Token);
        await Until(() => status.LastError is not null || status.LastSuccessAt is not null);
        Assert.Null(status.LastSuccessAt);
        Assert.Contains("app/bad.gz: Not gzip, or corrupt. Given up until it changes.", status.LastError, StringComparison.Ordinal);

        // Another object read to its end: healthy, and still so the poll after (not degraded again by the saved row).
        _bucket.Put("app/good.json", Lines("good"));
        await Until(() => status.LastSuccessAt is not null);
        var healthy = status.LastSuccessAt;
        await Until(() => status.LastSuccessAt > healthy);
        Assert.Null(status.LastError);
        await term.CancelAsync();
        await run;
    }

    [Fact]
    public async Task A_row_resumed_uncompressed_and_then_read_as_gzip_completes_once()
    {
        // Lines 1 to 3, the first stored before by an uncompressed read (to byte 5) at the same ETag.
        _bucket.Put("app/c.json.gz", Gzip(Lines("one", "two", "three")));
        var server = Start(new Dictionary<string, string>());
        await SeedAsync(server, "app/c.json.gz", lines: 1, offset: 5);
        var sink = new RecordingSink();
        var reader = Reader(server, ReaderOptions(), sink);

        await reader.PollAsync(_bucket, Ct, Ct);
        var row = Assert.Single(await ObjectsAsync(server));
        Assert.Equal((3L, 0L, true, false), (row.Lines, row.Offset, row.Completed, row.Unreadable));
        Assert.Equal(2, sink.Batches.Sum());

        // Done: not read (or stored) again.
        await reader.PollAsync(_bucket, Ct, Ct);
        Assert.Equal(2, sink.Batches.Sum());
        Assert.Equal(2, _bucket.OpensOf("app/c.json.gz"));
    }

    [Fact]
    public async Task A_row_resumed_uncompressed_and_then_read_as_gzip_that_isnt_is_given_up_once()
    {
        _bucket.Put("app/c.json", Lines("one", "two", "three"));
        var server = Start(new Dictionary<string, string>());
        await SeedAsync(server, "app/c.json", lines: 1, offset: 5);
        var reader = Reader(server, ReaderOptions(compression: S3Compression.Gzip), new RecordingSink());

        await reader.PollAsync(_bucket, Ct, Ct);
        var row = Assert.Single(await ObjectsAsync(server));
        Assert.Equal((1L, 0L, true, true), (row.Lines, row.Offset, row.Completed, row.Unreadable));
        var opens = _bucket.OpensOf("app/c.json");

        await reader.PollAsync(_bucket, Ct, Ct);
        Assert.Equal(opens, _bucket.OpensOf("app/c.json"));
    }

    [Fact]
    public async Task An_object_gone_since_it_was_listed_is_passed_over_quietly()
    {
        // Part-way read (a broken download), then deleted though still listed (a listing lagging behind).
        var lines = Enumerable.Range(1, S3BucketReader.BatchLines * 2).Select(i => $"line {i}").ToArray();
        var content = Lines(lines);
        _bucket.Put("app/gone.json", content);
        _bucket.BreakFirstReadAfter = content.Length * 3 / 4;
        _bucket.Fail("app/gone.json", attempt => attempt >= 2 ? new ObjectGoneException("app/gone.json") : null);
        var server = Start(Settings());

        await Until(() => _bucket.OpensOf("app/gone.json") >= 3);
        Assert.Empty(await ObjectsAsync(server));
        await Until(() => Status(server).LastError is null);
    }

    [Fact]
    public async Task A_late_progress_save_from_an_ended_term_does_not_move_progress_back()
    {
        var lines = Enumerable.Range(1, S3BucketReader.BatchLines * 2).Select(i => $"line {i}").ToArray();
        _bucket.Put("app/big.json", Lines(lines));

        // No input configured: the two leaders' readers are driven here.
        var server = Start(new Dictionary<string, string>());
        var options = new S3BucketOptions { Name = "archive", Bucket = "logs", Prefix = "app/", StartFrom = S3StartFrom.Beginning };
        S3BucketReader Reader(IInputSink sink) => new(
            options, _bucket, sink, server.Services.GetRequiredService<IServiceScopeFactory>(), server.Services.GetRequiredService<IngestMetrics>().S3,
            new InputStatus("s3", "archive"), new FailureText(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<S3BucketReader>.Instance);

        // The old leader is slow storing its first batch; its term ends meanwhile.
        var slow = new RecordingSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var term = new CancellationTokenSource();
        var old = Reader(slow).PollAsync(_bucket, term.Token, CancellationToken.None);
        await Until(() => slow.Calls == 1);
        await term.CancelAsync();

        // The next leader reads the whole object.
        await Reader(new RecordingSink()).PollAsync(_bucket, Ct, Ct);
        var done = Assert.Single(await ObjectsAsync(server));
        Assert.Equal((lines.Length, true), (done.Lines, done.Completed));

        // The old leader's batch is stored at last and its progress saved: behind the row, it changes nothing.
        slow.Gate.SetResult();
        try
        {
            await old;
        }
        catch (OperationCanceledException)
        {
        }

        var row = Assert.Single(await ObjectsAsync(server));
        Assert.Equal((done.Lines, done.Offset, true, done.UpdatedAt), (row.Lines, row.Offset, row.Completed, row.UpdatedAt));
    }

    [Fact]
    public async Task A_service_url_written_another_way_does_not_start_the_input_over()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        try
        {
            _bucket.Put("app/a.json", Lines("a"));
            await using (var first = TellTailFactory.WithDataPath(dataPath, Settings(("ServiceUrl", "http://minio.internal:9000/")), services: Services))
            {
                first.CreateAuthenticatedClient();
                Assert.Equal(["a"], Messages(await WaitForEventsAsync(first, 1)));

                // Saved normalised; set back to how an earlier version saved it (as configured).
                using var scope = first.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
                var input = await db.S3Inputs.SingleAsync(Ct);
                Assert.Equal("http://minio.internal:9000", input.Endpoint);
                input.Endpoint = "HTTP://Minio.Internal:9000/";
                await db.SaveChangesAsync(Ct);
            }

            SqliteConnection.ClearAllPools();
            _bucket.Put("app/b.json", Lines("b"));
            _server = TellTailFactory.WithDataPath(dataPath, Settings(("ServiceUrl", "http://MINIO.internal:9000")), services: Services);
            _server.CreateAuthenticatedClient();
            Assert.Equal(["a", "b"], Messages(await WaitForEventsAsync(_server, 2)));
            using var after = _server.Services.CreateScope();
            Assert.Equal("http://minio.internal:9000", (await after.ServiceProvider.GetRequiredService<MetadataDbContext>().S3Inputs.SingleAsync(Ct)).Endpoint);
        }
        finally
        {
            if (_server is not null)
            {
                await _server.DisposeAsync();
                _server = null;
            }

            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task Blank_lines_dont_save_progress_only_stored_events_do()
    {
        var sink = new RecordingSink();
        _bucket.Put("app/blank.json", Encoding.UTF8.GetBytes(new string('\n', S3BucketReader.BatchLines * 3) + $"{{\"message\":\"last {_run}\"}}\n"));
        var server = Start(Settings(), s => s.AddSingleton<IInputSink>(sink));

        await Until(async () => (await ObjectsAsync(server)).SingleOrDefault()?.Completed == true);
        Assert.Equal([1], sink.Batches);
    }

    [Fact]
    public async Task An_object_written_again_after_it_was_read_is_not_deleted_unread()
    {
        _bucket.Put("app/a.json", Lines("first"));
        _bucket.BeforeFirstDelete = () => _bucket.Put("app/a.json", Lines("second"));
        var server = Start(Settings(("AfterRead", "Delete")));

        Assert.Equal(["first", "second"], Messages(await WaitForEventsAsync(server, 2)));
        await Until(() => _bucket.Keys.Count == 0);
    }

    [Fact]
    public async Task A_batch_being_stored_when_the_term_ends_is_finished_and_not_stored_again()
    {
        var leadership = new FakeLeadership();
        var sink = new RecordingSink { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        _bucket.Put("app/a.json", Lines("a"));
        var server = Start(Settings(), s =>
        {
            s.AddSingleton<ILeaderElection>(leadership);
            s.AddSingleton<IInputSink>(sink);
        });

        leadership.Lead();
        await Until(() => sink.Calls == 1);
        leadership.Step_down();
        await Task.Delay(300, Ct);
        sink.Gate.SetResult();
        await Until(async () => (await ObjectsAsync(server)).SingleOrDefault()?.Completed == true);

        leadership.Lead();
        await PollsAsync(2);
        Assert.Equal([1], sink.Batches);
    }

    [Fact]
    public void The_inputs_stop_before_the_batch_writer_so_the_batches_they_drain_are_stored()
    {
        // Hosted services stop in reverse order: the writer must still run while the inputs finish their last batches.
        var server = Start(Settings());
        var services = server.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
        var writer = services.IndexOf(typeof(BatchWriter));
        Assert.True(writer >= 0);
        Assert.True(services.IndexOf(typeof(KafkaInputs)) > writer);
        Assert.True(services.IndexOf(typeof(S3Inputs)) > writer);
        Assert.True(server.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout > KafkaConsumer.DefaultDrainTimeout + S3BucketReader.DrainTimeout);
    }

    [Fact]
    public async Task Starting_from_now_is_the_services_time_not_the_servers()
    {
        // The service's clock an hour behind this server's.
        _bucket.ServiceTime = DateTimeOffset.UtcNow.AddHours(-1);
        _bucket.Put("app/old.json", Lines("old"), lastModified: DateTimeOffset.UtcNow.AddHours(-1).AddMinutes(-10));
        var server = Start(Settings(("StartFrom", "Now")));
        await PollsAsync(2);

        _bucket.Put("app/new.json", Lines("new"), lastModified: DateTimeOffset.UtcNow.AddHours(-1).AddSeconds(1));
        Assert.Equal(["new"], Messages(await WaitForEventsAsync(server, 1)));
    }

    [Fact]
    public async Task Starting_from_now_without_the_services_time_allows_for_a_clock_ahead()
    {
        var before = DateTimeOffset.UtcNow;
        var server = Start(Settings(("StartFrom", "Now")));
        await PollsAsync(1);

        using var scope = server.Services.CreateScope();
        var since = (await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().S3Inputs.SingleAsync(Ct)).Since!.Value;
        Assert.InRange(since, before - S3BucketReader.ClockMargin - TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow - S3BucketReader.ClockMargin);
    }

    [Fact]
    public async Task Read_objects_are_deleted_but_unreadable_ones_are_kept()
    {
        _bucket.Put("app/good.json", Lines("good"));
        _bucket.Put("app/bad.gz", Encoding.UTF8.GetBytes("not gzip at all"));
        var server = Start(Settings(("AfterRead", "Delete")));

        Assert.Equal(["good"], Messages(await WaitForEventsAsync(server, 1)));
        await PollsAsync(2);
        Assert.Equal(["app/bad.gz"], _bucket.Keys);

        // The deleted object's row is gone; the unreadable one's stays (so it isn't read again).
        Assert.Equal(["app/bad.gz"], (await ObjectsAsync(server)).Select(o => o.Key));
    }

    [Fact]
    public async Task A_failing_delete_shows_in_health_and_is_tried_again()
    {
        var failing = new IOException("The connection was reset.");
        _bucket.DeleteFailure = _ => failing;
        _bucket.Put("app/a.json", Lines("a"));
        var server = Start(Settings(("AfterRead", "Delete")));

        Assert.Equal(["a"], Messages(await WaitForEventsAsync(server, 1)));
        await Until(() => Status(server).LastError?.Contains("Delete of app/a.json failed", StringComparison.Ordinal) == true);
        Assert.Equal(["app/a.json"], _bucket.Keys);

        _bucket.DeleteFailure = null;
        await Until(() => _bucket.Keys.Count == 0);
        await Until(() => Status(server).LastError is null);
        Assert.Equal(["a"], Messages(await WaitForEventsAsync(server, 1)));
    }

    [Fact]
    public async Task An_object_too_large_to_copy_is_read_but_not_moved()
    {
        _bucket.Put("app/huge.json", Lines("huge"), size: S3BucketReader.MaxMoveBytes + 1);
        var server = Start(Settings(("AfterRead", "Move"), ("MoveToPrefix", "done/")));

        Assert.Equal(["huge"], Messages(await WaitForEventsAsync(server, 1)));
        await PollsAsync(2);
        Assert.Equal(["app/huge.json"], _bucket.Keys);
        Assert.True(Assert.Single(await ObjectsAsync(server)).Completed);
        Assert.Null(Status(server).LastError);
    }

    [Fact]
    public async Task Read_objects_are_moved_out_of_the_prefix()
    {
        _bucket.Put("app/2026/a.json", Lines("moved"));
        var server = Start(Settings(("AfterRead", "Move"), ("MoveToPrefix", "done/")));

        Assert.Equal(["moved"], Messages(await WaitForEventsAsync(server, 1)));
        await Until(() => _bucket.Keys.SequenceEqual(["done/2026/a.json"]));
        await PollsAsync(1);
        Assert.Empty(await ObjectsAsync(server));
    }

    [Fact]
    public async Task Lines_that_cant_be_read_are_skipped()
    {
        var text = $"{{\"message\":\"ok {_run}\"}}\nnot json {_run}\n{{\"message\":\"{new string('x', 200)} {_run}\"}}\n";
        _bucket.Put("app/mixed.json", Encoding.UTF8.GetBytes(text));
        var server = Start(Settings(("MaxLineBytes", "100")));

        Assert.Equal(["ok"], Messages(await WaitForEventsAsync(server, 1)));
        Assert.Equal(3, Assert.Single(await ObjectsAsync(server)).Lines);
    }

    [Fact]
    public async Task Events_are_attributed_to_the_configured_api_key()
    {
        // The key is created by a first run of the server, then configured for the input.
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        string token;
        int keyId;
        await using (var setup = TellTailFactory.WithDataPath(dataPath))
        {
            var admin = setup.CreateAuthenticatedClient();
            var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = "archive", appliedProperties = new Dictionary<string, string> { ["tenant"] = "acme" } }, Ct);
            response.EnsureSuccessStatusCode();
            var created = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
            token = created.GetProperty("token").GetString()!;
            keyId = created.GetProperty("apiKey").GetProperty("id").GetInt32();
        }

        _bucket.Put("app/a.json", Lines("keyed"));
        var settings = Settings(("ApiKey", token));
        _server = TellTailFactory.WithDataPath(dataPath, settings, services: Services);
        try
        {
            _server.CreateAuthenticatedClient();
            var e = Assert.Single(await WaitForEventsAsync(_server, 1));
            Assert.Equal((uint)keyId, e.ApiKeyId);
            Assert.Equal("acme", e.Attributes["tenant"].GetString());
        }
        finally
        {
            await _server.DisposeAsync();
            _server = null;
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task An_unknown_api_key_stores_nothing_and_degrades_health()
    {
        _bucket.Put("app/a.json", Lines("never"));
        var server = Start(Settings(("ApiKey", "tt_not_a_key")));

        var client = server.CreateClient();
        await Until(async () => await (await client.GetAsync("/health/ready", Ct)).Content.ReadAsStringAsync(Ct) == "Degraded");
        Assert.Empty(await WaitForEventsAsync(server, 0));
        var status = server.Services.GetRequiredService<InputStatuses>().Get("s3", "archive");
        Assert.Contains("not an active API key", status.LastError, StringComparison.Ordinal);
        Assert.Empty(await ObjectsAsync(server));
    }

    [Fact]
    public async Task Only_the_leader_reads_and_a_new_term_carries_on()
    {
        var leadership = new FakeLeadership();
        _bucket.Put("app/a.json", Lines("first"));
        var server = Start(Settings(), services => services.AddSingleton<ILeaderElection>(leadership));

        await PollsAsync(2);
        Assert.Equal(0, _bucket.Lists);

        leadership.Lead();
        Assert.Equal(["first"], Messages(await WaitForEventsAsync(server, 1)));

        leadership.Step_down();
        await PollsAsync(1);
        var lists = _bucket.Lists;
        _bucket.Put("app/b.json", Lines("second"));
        await PollsAsync(2);
        Assert.Equal(lists, _bucket.Lists);
        Assert.Equal(-1, server.Services.GetRequiredService<InputStatuses>().Get("s3", "archive").Backlog);

        leadership.Lead();
        Assert.Equal(["first", "second"], Messages(await WaitForEventsAsync(server, 2)));
    }

    private Dictionary<string, string> Settings(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string>
        {
            ["Ingest:S3:Buckets:0:Name"] = "archive",
            ["Ingest:S3:Buckets:0:Bucket"] = "logs",
            ["Ingest:S3:Buckets:0:Prefix"] = "app/",
            ["Ingest:S3:Buckets:0:Format"] = "Json",
            ["Ingest:S3:Buckets:0:StartFrom"] = "Beginning",
            ["Ingest:S3:Buckets:0:PollInterval"] = "00:00:01",
        };
        foreach (var (key, value) in extra)
        {
            settings[$"Ingest:S3:Buckets:0:{key}"] = value;
        }

        return settings;
    }

    private void Services(IServiceCollection services) => services.AddSingleton<IObjectStoreFactory>(_bucket);

    /// <summary>The input of <see cref="Settings"/>, for a reader driven by the test (<see cref="Reader"/>).</summary>
    private static S3BucketOptions ReaderOptions(S3Compression compression = S3Compression.Auto, TimeSpan? pollInterval = null) => new()
    {
        Name = "archive",
        Bucket = "logs",
        Prefix = "app/",
        StartFrom = S3StartFrom.Beginning,
        Compression = compression,
        PollInterval = pollInterval ?? TimeSpan.FromSeconds(1),
    };

    /// <summary>A reader of <paramref name="options"/> driven by the test, on a server with no input configured.</summary>
    private S3BucketReader Reader(TellTailFactory server, S3BucketOptions options, IInputSink sink, InputStatus? status = null) => new(
        options, _bucket, sink, server.Services.GetRequiredService<IServiceScopeFactory>(), server.Services.GetRequiredService<IngestMetrics>().S3,
        status ?? new InputStatus("s3", options.Name!), new FailureText(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<S3BucketReader>.Instance);

    /// <summary>Saves the input of <see cref="ReaderOptions"/> with <paramref name="key"/> part-way read at its current ETag.</summary>
    private async Task SeedAsync(TellTailFactory server, string key, long lines, long offset)
    {
        var item = await _bucket.ListAsync("app/", Ct).SingleAsync(o => o.Key == key, Ct);
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        db.S3Inputs.Add(new S3InputState { Name = "archive", Bucket = "logs", Prefix = "app/", CreatedAt = DateTimeOffset.UtcNow });
        db.S3InputObjects.Add(new S3InputObject { Input = "archive", Key = key, ETag = item.ETag, Lines = lines, Offset = offset, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
    }

    private TellTailFactory Start(Dictionary<string, string> settings, Action<IServiceCollection>? services = null)
    {
        _server = TellTailFactory.With(settings, s =>
        {
            Services(s);
            services?.Invoke(s);
        });
        _server.CreateAuthenticatedClient();
        return _server;
    }

    private byte[] Lines(params string[] messages) =>
        Encoding.UTF8.GetBytes(string.Concat(messages.Select(m => $"{{\"message\":\"{m} {_run}\"}}\n")));

    private static byte[] Gzip(byte[] content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            gzip.Write(content);
        }

        return output.ToArray();
    }

    private static byte[] GzipZeros(int length)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize))
        {
            var zeros = new byte[1024 * 1024];
            for (var written = 0; written < length; written += zeros.Length)
            {
                gzip.Write(zeros, 0, Math.Min(zeros.Length, length - written));
            }
        }

        return output.ToArray();
    }

    private static InputStatus Status(TellTailFactory server) => server.Services.GetRequiredService<InputStatuses>().Get("s3", "archive");

    private List<string> Messages(List<EventDto> events) =>
        [.. events.Select(e => e.Message.Replace($" {_run}", "", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    private static async Task<List<S3InputObject>> ObjectsAsync(TellTailFactory server)
    {
        using var scope = server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().S3InputObjects.AsNoTracking()
            .OrderBy(o => o.Key).ToListAsync(Ct);
    }

    /// <summary>Waits about <paramref name="polls"/> poll intervals (1 s each).</summary>
    private static Task PollsAsync(int polls) => Task.Delay(TimeSpan.FromSeconds(polls) + TimeSpan.FromMilliseconds(500), Ct);

    private async Task<List<EventDto>> WaitForEventsAsync(TellTailFactory server, int count)
    {
        var client = server.CreateAuthenticatedClient();
        var filter = Uri.EscapeDataString($"@Message ci_contains '{_run}'");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var events = await AllAsync();
            if (events.Count >= count || DateTime.UtcNow > deadline)
            {
                // A moment more (over a poll), so an event stored twice would show up too.
                await Task.Delay(1500, Ct);
                return await AllAsync();
            }

            await Task.Delay(100, Ct);
        }

        async Task<List<EventDto>> AllAsync()
        {
            List<EventDto> all = [];
            string? next = null;
            do
            {
                var page = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=1000&filter={filter}{(next is null ? "" : $"&after={Uri.EscapeDataString(next)}")}", Ct))!;
                all.AddRange(page.Events);
                next = page.Next;
            }
            while (next is not null);

            return all;
        }
    }

    private static async Task Until(Func<bool> condition) => await Until(() => Task.FromResult(condition()));

    private static async Task<T> UntilAsync<T>(Func<Task<T?>> value, TimeSpan? timeout = null)
        where T : class
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            if (await value() is { } result)
            {
                return result;
            }

            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(100, Ct);
        }
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>One in-memory bucket; can break its first download part-way, or fail an object's downloads.</summary>
    private sealed class FakeBucket : IObjectStoreFactory, IObjectStore
    {
        private readonly ConcurrentDictionary<string, (byte[] Content, string ETag, DateTimeOffset LastModified, string? ContentEncoding, long? Size)> _objects = new();
        private readonly ConcurrentDictionary<string, Func<int, Exception?>> _failures = new();
        private readonly ConcurrentDictionary<string, int> _opens = new();
        private readonly ConcurrentDictionary<string, long> _bytesRead = new();
        private readonly ConcurrentQueue<long> _offsets = new();
        private int _version;
        private int _lists;
        private int _reads;

        public int Lists => _lists;

        public int Reads => _reads;

        /// <summary>The offsets downloads asked for, in order.</summary>
        public List<long> Offsets => [.. _offsets];

        /// <summary>The first download throws after this many bytes.</summary>
        public int? BreakFirstReadAfter { get; set; }

        /// <summary>Every download throws after this many bytes (of its own: a range's from its start).</summary>
        public int? BreakEveryReadAfter { get; set; }

        /// <summary>Awaited before a download (of a key, at an attempt: 1, 2, ...) is served, after <see cref="Fail"/>.</summary>
        public Func<string, int, Task>? BeforeOpen { get; set; }

        /// <summary>What deletes (and moves) of a key throw, if anything.</summary>
        public Func<string, Exception?>? DeleteFailure { get; set; }

        /// <summary>What <see cref="ServiceTimeAsync"/> says (null: the service gives no time).</summary>
        public DateTimeOffset? ServiceTime { get; set; }

        /// <summary>Runs before the first delete (to write the object again, say).</summary>
        public Action? BeforeFirstDelete { get; set; }

        public int OpensOf(string key) => _opens.GetValueOrDefault(key);

        /// <summary>Bytes of <paramref name="key"/> its downloads read, all together (as stored: compressed when it is).</summary>
        public long BytesRead(string key) => _bytesRead.GetValueOrDefault(key);

        /// <summary>Downloads of <paramref name="key"/> throw what <paramref name="failure"/> gives for the attempt (1, 2, ...), if anything.</summary>
        public void Fail(string key, Func<int, Exception?>? failure)
        {
            if (failure is null)
            {
                _failures.TryRemove(key, out _);
            }
            else
            {
                _failures[key] = failure;
            }
        }

        public List<string> Keys => [.. _objects.Keys.Order(StringComparer.Ordinal)];

        /// <param name="size">The size listed, when not the content's (a huge object, say).</param>
        public void Put(string key, byte[] content, DateTimeOffset? lastModified = null, string? contentEncoding = null, long? size = null) =>
            _objects[key] = (content, $"\"etag-{Interlocked.Increment(ref _version)}\"", lastModified ?? DateTimeOffset.UtcNow, contentEncoding, size);

        public IObjectStore Create(S3BucketOptions options) => this;

        public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lists);
            await Task.Yield();
            foreach (var (key, o) in _objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                yield return new StoredObject(key, o.ETag, o.Size ?? o.Content.Length, o.LastModified);
            }
        }

        public Task<DateTimeOffset?> ServiceTimeAsync(string prefix, CancellationToken cancellationToken) => Task.FromResult(ServiceTime);

        public async Task<ObjectContent> OpenAsync(string key, string etag, long offset, CancellationToken cancellationToken)
        {
            var attempt = _opens.AddOrUpdate(key, 1, (_, n) => n + 1);
            if (_failures.TryGetValue(key, out var fail) && fail(attempt) is { } failure)
            {
                throw failure;
            }

            if (BeforeOpen is { } before)
            {
                await before(key, attempt).WaitAsync(cancellationToken);
            }

            if (!_objects.TryGetValue(key, out var o) || o.ETag != etag)
            {
                throw new ObjectGoneException(key);
            }

            _offsets.Enqueue(offset);
            Stream stream = new CountingStream(new MemoryStream(o.Content, (int)offset, o.Content.Length - (int)offset), n => _bytesRead.AddOrUpdate(key, n, (_, total) => total + n));
            if (Interlocked.Increment(ref _reads) == 1 && BreakFirstReadAfter is { } after)
            {
                stream = new BreakingStream(stream, after);
            }
            else if (BreakEveryReadAfter is { } every)
            {
                stream = new BreakingStream(stream, every);
            }

            return new ObjectContent(stream, o.ContentEncoding, null, offset);
        }

        public Task DeleteAsync(string key, string etag, CancellationToken cancellationToken)
        {
            if (BeforeFirstDelete is { } before)
            {
                BeforeFirstDelete = null;
                before();
            }

            if (DeleteFailure?.Invoke(key) is { } failure)
            {
                throw failure;
            }

            if (_objects.TryGetValue(key, out var o) && o.ETag != etag)
            {
                throw new ObjectGoneException(key);
            }

            _objects.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task MoveAsync(string key, string etag, string destinationKey, CancellationToken cancellationToken)
        {
            if (DeleteFailure?.Invoke(key) is { } failure)
            {
                throw failure;
            }

            if (_objects.TryGetValue(key, out var o) && o.ETag != etag)
            {
                throw new ObjectGoneException(key);
            }

            if (_objects.TryRemove(key, out o))
            {
                _objects[destinationKey] = o;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Records the size of each batch it's given (empty ones too) and stores nothing; can hold the stores (<see cref="Gate"/>).</summary>
    private sealed class RecordingSink : IInputSink
    {
        private readonly ConcurrentQueue<int> _batches = new();
        private int _calls;

        public TaskCompletionSource? Gate { get; init; }

        public int Calls => _calls;

        public List<int> Batches => [.. _batches];

        public async Task StoreAsync(IReadOnlyList<TellTail.Core.Events.LogEvent> events, string? apiKey, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (Gate is not null)
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }

            _batches.Enqueue(events.Count);
        }
    }

    /// <summary>Reports the bytes read from it.</summary>
    private sealed class CountingStream(Stream inner, Action<long> read) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            read(n);
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Throws (as a dropped connection would) once <c>after</c> bytes were read.</summary>
    private sealed class BreakingStream(Stream inner, int after) : Stream
    {
        private int _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read >= after)
            {
                throw new IOException("The connection was reset.");
            }

            var read = inner.Read(buffer, offset, Math.Min(count, after - _read));
            _read += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Leadership the test hands out and takes back.</summary>
    private sealed class FakeLeadership : ILeaderElection
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource<CancellationToken> _term = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? _current;

        public async ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken)
        {
            Task<CancellationToken> term;
            lock (_lock)
            {
                term = _term.Task;
            }

            return await term.WaitAsync(cancellationToken);
        }

        public void Lead()
        {
            lock (_lock)
            {
                _current = new CancellationTokenSource();
                _term.TrySetResult(_current.Token);
            }
        }

        public void Step_down()
        {
            lock (_lock)
            {
                _term = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _current?.Cancel();
            }
        }
    }
}

/// <summary>
/// An object storage input against an S3-compatible service (S3Mock, which takes conditional gets, copies and deletes)
/// with the AWS SDK client (<see cref="AwsObjectStoreFactory"/>): plain and gzip objects are read and then moved (a
/// conditional copy, then a conditional delete). Skipped without Docker.
/// </summary>
public sealed class S3ServiceTests : IAsyncDisposable
{
    private const string Bucket = "telltail-logs";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // S3Mock checks no credentials; they are sent (signed) all the same.
    private const string AccessKey = "telltail";
    private const string SecretKey = "telltail-s3-secret";

    private IContainer? _s3;
    private TellTailFactory? _server;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (_s3 is not null)
        {
            await _s3.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Plain_and_gzip_objects_are_read_from_an_s3_service_and_moved()
    {
        try
        {
            // Ready once it serves requests (not merely once the port is open). Path-style addressing only.
            _s3 = new ContainerBuilder("adobe/s3mock:5.2.3")
                .WithPortBinding(9090, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9090).ForPath("/favicon.ico")))
                .Build();
            await _s3.StartAsync(Ct);
        }
        catch (DockerUnavailableException)
        {
            Assert.Skip("Docker is not available.");
        }

        var url = $"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(9090)}";
        using var s3 = new AmazonS3Client(
            new BasicAWSCredentials(AccessKey, SecretKey),
            new AmazonS3Config
            {
                ServiceURL = url,
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });

        // The container reports ready once its port answers; retry until the bucket can be made.
        await Until(async () =>
        {
            try
            {
                await s3.PutBucketAsync(Bucket, Ct);
                return true;
            }
            catch (AmazonServiceException ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou")
            {
                return true;
            }
            catch (Exception ex) when (ex is AmazonServiceException or HttpRequestException or IOException)
            {
                return false;
            }
        });

        var run = Guid.NewGuid().ToString("N");
        await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "app/plain.log", ContentBody = $"2026-12-07T10:00:00Z ERROR plain {run}\nINFO second {run}\n" }, Ct);
        using (var gz = new MemoryStream())
        {
            using (var gzip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes($"WARN zipped {run}\n"));
            }

            gz.Position = 0;
            await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "app/zipped.log.gz", InputStream = gz }, Ct);
        }

        _server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:S3:Buckets:0:Name"] = "s3",
            ["Ingest:S3:Buckets:0:Bucket"] = Bucket,
            ["Ingest:S3:Buckets:0:Prefix"] = "app/",
            ["Ingest:S3:Buckets:0:ServiceUrl"] = url,
            ["Ingest:S3:Buckets:0:ForcePathStyle"] = "true",
            ["Ingest:S3:Buckets:0:AccessKeyId"] = AccessKey,
            ["Ingest:S3:Buckets:0:SecretAccessKey"] = SecretKey,
            ["Ingest:S3:Buckets:0:Format"] = "Text",
            ["Ingest:S3:Buckets:0:StartFrom"] = "Beginning",
            ["Ingest:S3:Buckets:0:PollInterval"] = "00:00:01",
            ["Ingest:S3:Buckets:0:AfterRead"] = "Move",
            ["Ingest:S3:Buckets:0:MoveToPrefix"] = "done/",
        });
        var client = _server.CreateAuthenticatedClient();
        var filter = Uri.EscapeDataString($"@Message ci_contains '{run}'");
        List<EventDto> events = [];
        await Until(async () =>
        {
            events = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct))!.Events;
            return events.Count >= 3;
        });

        Assert.Equal(3, events.Count);
        Assert.Contains(events, e => e.Message == $"2026-12-07T10:00:00Z ERROR plain {run}" && e.Level == "Error");
        Assert.Contains(events, e => e.Message == $"WARN zipped {run}" && e.Level == "Warning");
        await Until(async () =>
        {
            var keys = (await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket }, Ct)).S3Objects?.Select(o => o.Key).Order().ToList() ?? [];
            return keys.SequenceEqual(["done/plain.log", "done/zipped.log.gz"]);
        });
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(250, Ct);
        }
    }
}
