using System.Text;
using System.Text.Json;
using TellTail.Agent.Inputs;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Agent.Tests;

/// <summary>
/// <see cref="FileInput"/>: reading appends, rotation (rename and copy-truncate), deleted and new files, checkpoints across
/// restarts (at-least-once), multi-line events, long lines, encodings, and what each line becomes.
/// </summary>
public sealed class FileInputTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly ManualTime _time = new();
    private readonly CapturingSink _sink = new();
    private readonly List<FileInput> _inputs = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Logs => Directory.CreateDirectory(_folder["logs"]).FullName;

    private string State => _folder["state"];

    public void Dispose()
    {
        _inputs.ForEach(i => i.Dispose());
        _folder.Dispose();
    }

    [Fact]
    public async Task Files_present_on_the_first_run_start_at_their_end_and_later_lines_are_read()
    {
        Write("app.log", "old 1\nold 2\n");
        var input = Start();
        await ReadAsync(input);
        Assert.Empty(_sink.Events);

        Append("app.log", "new 1\nnew 2\n");
        await ReadAsync(input);
        Assert.Equal(["new 1", "new 2"], _sink.Messages);
        var e = _sink.Events[0];
        Assert.Equal(Path.Combine(Logs, "app.log"), e.Attributes[LineParser.FilePathAttribute].GetString());
        Assert.Equal("test-host", e.Resource["host.name"]);
        Assert.Equal(LogLevels.Information, e.Level);
    }

    [Fact]
    public async Task StartAt_beginning_reads_existing_content_and_files_created_later_are_read_from_their_start()
    {
        Write("a.log", "a1\n");
        var input = Start(o => o.StartAt = "beginning");
        await ReadAsync(input);
        Assert.Equal(["a1"], _sink.Messages);

        Write("b.log", "b1\nb2\n");
        await ReadAsync(input);
        Assert.Equal(["a1", "b1", "b2"], _sink.Messages);
    }

    [Fact]
    public async Task A_partial_last_line_waits_for_its_newline()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "complete\npart");
        await ReadAsync(input);
        Assert.Equal(["complete"], _sink.Messages);

        Append("app.log", "ial line\n");
        await ReadAsync(input);
        Assert.Equal(["complete", "partial line"], _sink.Messages);
    }

    [Fact]
    public async Task Checkpoints_resume_after_a_restart_without_rereading()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "one\ntwo\n");
        await ReadAsync(input);
        input.Dispose();

        Append("app.log", "three\n");
        var restarted = Start();
        await ReadAsync(restarted);
        Assert.Equal(["one", "two", "three"], _sink.Messages);
    }

    [Fact]
    public async Task Checkpoints_move_only_once_events_are_buffered()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "kept 1\nkept 2\n");

        // The buffer can't be written: the input retries until stopped, and saves no checkpoint past the events.
        _sink.Fail = true;
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.EndedAsync(input.PollAsync(stop.Token), "the pass"));
        }

        input.Dispose();
        _sink.Fail = false;
        var restarted = Start();
        await ReadAsync(restarted);
        Assert.Equal(["kept 1", "kept 2"], _sink.Messages);
    }

    [Fact]
    public async Task A_file_renamed_away_is_read_to_its_end_and_the_new_file_from_its_start()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "before\n");
        await ReadAsync(input);

        // The writer still writes to the renamed file for a moment, then to a new app.log.
        Append("app.log", "late 1\n");
        File.Move(Path.Combine(Logs, "app.log"), Path.Combine(Logs, "app.log.1"));
        Append("app.log.1", "late 2\n");
        Write("app.log", "fresh\n");
        await ReadAsync(input);
        Assert.Equal(["before", "late 1", "late 2", "fresh"], _sink.Messages);
        Assert.Equal(2, input.Open.Count);

        // Closed once it stopped growing for a while.
        _time.Advance(FileInput.GoneGrace);
        await ReadAsync(input);
        Assert.Single(input.Open);
        Assert.Equal(Path.Combine(Logs, "app.log"), input.Open.Values.Single().Path);
    }

    [Fact]
    public async Task A_truncated_file_is_read_again_from_its_start()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "a fairly long first line\nanother line\n");
        await ReadAsync(input);

        // Copy-truncate: the file is emptied in place and written again.
        using (var stream = new FileStream(Path.Combine(Logs, "app.log"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.SetLength(0);
        }

        Append("app.log", "after\n");
        await ReadAsync(input);
        Assert.Equal(["a fairly long first line", "another line", "after"], _sink.Messages);
    }

    [Fact]
    public async Task A_file_truncated_and_written_past_where_it_was_read_is_read_again_from_its_start()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "first line\n");
        await ReadAsync(input);

        // Copy-truncate, and more written than was read before the agent looked: it never sees the file shorter.
        using (var stream = new FileStream(Path.Combine(Logs, "app.log"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.SetLength(0);
        }

        Append("app.log", "rotated, then a much longer line\n");
        await ReadAsync(input);
        Assert.Equal(["first line", "rotated, then a much longer line"], _sink.Messages);
    }

    [Fact]
    public async Task A_file_truncated_and_written_past_where_it_was_read_is_read_again_from_its_start_between_scans()
    {
        var input = Start(o => o.Multiline.Enabled = false);
        await PollAsync(input);
        Write("app.log", "first line\n");
        await PollAsync(input);
        Assert.Equal(["first line"], _sink.Messages);

        // Copy-truncate and a longer line, seen by a pass a change notification wakes (no scan): it is read whole, from
        // the start, not from where the old content ended.
        using (var stream = new FileStream(Path.Combine(Logs, "app.log"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.SetLength(0);
        }

        Append("app.log", "rotated, then a much longer line\n");
        var scans = input.Scans;
        while (await input.PollAsync(scan: false, Ct))
        {
        }

        Assert.Equal(scans, input.Scans);
        Assert.Equal(["first line", "rotated, then a much longer line"], _sink.Messages);

        // The checkpoint is of the new content: a restart reads nothing again.
        input.Dispose();
        var restarted = Start(o => o.Multiline.Enabled = false);
        await PollAsync(restarted);
        Assert.Equal(2, _sink.Messages.Count);
    }

    [Fact]
    public async Task Change_notifications_open_new_and_idle_closed_files_that_match()
    {
        var input = Start(o =>
        {
            o.Multiline.Enabled = false;
            o.Exclude = ["skip-*.log"];
        });
        await PollAsync(input);
        var scans = input.Scans;

        // A new file: opened by the pass the notification wakes, without a scan.
        Write("new.log", "hello\n");
        Write("skip-me.log", "excluded\n");
        Write("other.txt", "not matched\n");
        foreach (var name in new[] { "new.log", "skip-me.log", "other.txt" })
        {
            input.Changed(Path.Combine(Logs, name));
        }

        while (await input.PollAsync(scan: false, Ct))
        {
        }

        Assert.Equal(["hello"], _sink.Messages);
        Assert.Single(input.Open);

        // Closed for being idle, then written again: reopened at its checkpoint.
        _time.Advance(FileInput.IdleClose);
        await input.PollAsync(scan: false, Ct);
        Assert.Empty(input.Open);
        Append("new.log", "again\n");
        input.Changed(Path.Combine(Logs, "new.log"));
        while (await input.PollAsync(scan: false, Ct))
        {
        }

        Assert.Equal(["hello", "again"], _sink.Messages);
        Assert.Equal(scans, input.Scans);
    }

    [Fact]
    public async Task A_file_rotated_to_a_name_that_still_matches_is_neither_read_again_nor_cut_short()
    {
        var input = Start(o => o.Paths = [Path.Combine(Logs, "app.log*")]);
        await ReadAsync(input);
        Write("app.log", "one\ntwo\n");
        await ReadAsync(input);

        Append("app.log", "three\n");
        File.Move(Path.Combine(Logs, "app.log"), Path.Combine(Logs, "app.log.1"));
        Append("app.log.1", "four\n");
        Write("app.log", "fresh\n");
        await ReadAsync(input);
        Assert.Equal(["four", "fresh", "one", "three", "two"], _sink.Messages.Order());

        // Still found under its new name: not gone, and its tail is still read.
        _time.Advance(FileInput.GoneGrace);
        await ReadAsync(input);
        Assert.Equal(2, input.Open.Count);
        Append("app.log.1", "five\n");
        await ReadAsync(input);
        Assert.Equal("five", _sink.Messages[^1]);
        Assert.Equal(6, _sink.Messages.Count);

        // After a restart, the rotated file resumes from its checkpoint.
        input.Dispose();
        Append("app.log.1", "six\n");
        var restarted = Start(o => o.Paths = [Path.Combine(Logs, "app.log*")]);
        await ReadAsync(restarted);
        Assert.Equal("six", _sink.Messages[^1]);
        Assert.Equal(7, _sink.Messages.Count);
    }

    [Fact]
    public async Task An_idle_file_stays_closed_until_it_changes()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "line\n");
        await ReadAsync(input);
        Assert.Single(input.Open);

        _time.Advance(FileInput.IdleClose);
        await ReadAsync(input);
        Assert.Empty(input.Open);

        // Scans see it unchanged: it isn't opened again.
        var opened = input.Opened;
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await ReadAsync(input);
        }

        Assert.Empty(input.Open);
        Assert.Equal(opened, input.Opened);

        Append("app.log", "grown\n");
        await ReadAsync(input);
        Assert.Single(input.Open);
        Assert.Equal(["line", "grown"], _sink.Messages);
    }

    [Fact]
    public async Task Scans_open_only_changed_files_and_nothing_is_saved_when_nothing_moved()
    {
        for (var i = 0; i < 50; i++)
        {
            Write($"idle-{i:00}.log", "x\n");
        }

        Write("busy.log", "");
        var input = Start(o => o.Multiline.Enabled = false);
        await ReadAsync(input);
        Assert.Equal(51, input.Open.Count);

        var (opened, saves) = (input.Opened, input.Saves);
        Append("busy.log", "a\n");
        await PollAsync(input);
        Assert.Equal(["a"], _sink.Messages);
        Assert.Equal(opened + 1, input.Opened);
        Assert.Equal(saves + 1, input.Saves);

        // Nothing new: no file opened, no checkpoint written.
        await PollAsync(input);
        Assert.Equal((opened + 1, saves + 1), (input.Opened, input.Saves));
    }

    [Fact]
    public async Task Between_scans_change_notifications_read_only_the_open_files()
    {
        for (var i = 0; i < 20; i++)
        {
            Write($"idle-{i:00}.log", "x\n");
        }

        Write("busy.log", "");
        var input = Start(o => o.Multiline.Enabled = false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = Task.Run(() => input.RunAsync(stop.Token), Ct);
        await Wait.UntilAsync(() => input.Scans == 1 && input.Open.Count == 21, "the first scan");

        // The clock stands still, so no scan is due: every line is read from the open file without matching the globs again.
        for (var i = 0; i < 10; i++)
        {
            Append("busy.log", $"line {i}\n");
            await Task.Delay(30, Ct);
        }

        await Wait.UntilAsync(() => _sink.Events.Count == 10, "the lines were read");
        Assert.Equal(1, input.Scans);

        _time.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => input.Scans == 2, "a scan once the interval passed");
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.EndedAsync(run, "the input"));
    }

    [Fact]
    public async Task A_deleted_file_is_closed()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "line\n");
        await ReadAsync(input);
        File.Delete(Path.Combine(Logs, "app.log"));
        await ReadAsync(input);
        _time.Advance(FileInput.GoneGrace);
        await ReadAsync(input);
        Assert.Empty(input.Open);
        Assert.Equal(["line"], _sink.Messages);
    }

    [Fact]
    public async Task Globs_pick_up_new_files_in_subfolders_and_skip_excluded_ones()
    {
        var input = Start(o =>
        {
            o.Paths = [Path.Combine(Logs, "**", "*.log")];
            o.Exclude = ["*debug*", Path.Combine(Logs, "skip", "**")];
        });
        await ReadAsync(input);
        Directory.CreateDirectory(Path.Combine(Logs, "svc", "deep"));
        Directory.CreateDirectory(Path.Combine(Logs, "skip"));
        Write(Path.Combine("svc", "deep", "x.log"), "deep\n");
        Write("top.log", "top\n");
        Write("debug.log", "excluded by name\n");
        Write(Path.Combine("skip", "y.log"), "excluded by path\n");
        Write("notes.txt", "not matched\n");
        await ReadAsync(input);
        Assert.Equal(["deep", "top"], _sink.Messages.Order());
    }

    [Fact]
    public void Globs_sharing_a_folder_watch_its_subfolders_when_any_of_them_lists_them()
    {
        var shallow = Glob.Parse(Path.Combine(Logs, "*.log"))!;
        var deep = Glob.Parse(Path.Combine(Logs, "**", "*.log"))!;
        var other = Glob.Parse(Path.Combine(_folder["other"], "*.txt"))!;

        var roots = FileInput.WatchRoots([shallow, deep, other]).ToList();

        Assert.Equal([(shallow.Root, true), (other.Root, false)], roots);
    }

    [Fact]
    public async Task Stack_traces_join_the_line_before_and_wait_for_more_until_the_timeout()
    {
        var input = Start();
        await PollAsync(input);
        Write("app.log", """
            2026-12-06 10:00:00 ERROR Payment failed
            System.InvalidOperationException: boom
               at Shop.Pay() in Pay.cs:line 10
               at Shop.Run()
            --- End of stack trace from previous location ---
            Caused by: something
            2026-12-06 10:00:01 INFO Next event
            """ + "\n");
        await PollAsync(input);
        Assert.Equal(
            [
                "2026-12-06 10:00:00 ERROR Payment failed\nSystem.InvalidOperationException: boom\n   at Shop.Pay() in Pay.cs:line 10\n" +
                "   at Shop.Run()\n--- End of stack trace from previous location ---\nCaused by: something",
            ],
            _sink.Messages);
        Assert.Equal(LogLevels.Error, _sink.Events[0].Level);

        // The last event waits for more lines, until the timeout.
        _time.Advance(TimeSpan.FromSeconds(1));
        await PollAsync(input);
        Assert.Single(_sink.Events);
        _time.Advance(TimeSpan.FromSeconds(1));
        await PollAsync(input);
        Assert.Equal("2026-12-06 10:00:01 INFO Next event", _sink.Messages[1]);
        Assert.Equal(LogLevels.Information, _sink.Events[1].Level);
    }

    [Fact]
    public async Task Python_tracebacks_are_one_event()
    {
        var input = Start();
        await PollAsync(input);
        Write("app.log", "ERROR:root:failed\nTraceback (most recent call last):\n  File \"x.py\", line 1, in <module>\nValueError: bad\nINFO:root:next\n");
        await PollAsync(input);
        Assert.Equal(["ERROR:root:failed\nTraceback (most recent call last):\n  File \"x.py\", line 1, in <module>\nValueError: bad"], _sink.Messages);
    }

    [Fact]
    public async Task A_start_pattern_decides_where_events_begin()
    {
        var input = Start(o => o.Multiline.StartPattern = @"^\d{4}-\d{2}-\d{2}");
        await PollAsync(input);
        Write("app.log", "2026-12-06 10:00:00 ERROR Payment failed\nSystem.Exception: boom\nat X\n2026-12-06 10:00:01 INFO Next\n");
        await PollAsync(input);
        Assert.Equal(["2026-12-06 10:00:00 ERROR Payment failed\nSystem.Exception: boom\nat X"], _sink.Messages);
        Assert.Equal(LogLevels.Error, _sink.Events[0].Level);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 6, 10, 0, 0))).ToUniversalTime(), _sink.Events[0].Timestamp);
    }

    [Fact]
    public async Task An_event_waiting_for_more_lines_is_read_again_after_a_restart()
    {
        var input = Start();
        await PollAsync(input);
        Write("app.log", "first\nError: boom\n   at A\n");
        await PollAsync(input);
        Assert.Equal(["first"], _sink.Messages);
        input.Dispose();

        var restarted = Start();
        await PollAsync(restarted);
        _time.Advance(TimeSpan.FromSeconds(2));
        await PollAsync(restarted);
        Assert.Equal(["first", "Error: boom\n   at A"], _sink.Messages);
    }

    [Fact]
    public async Task Lines_beyond_MaxLineBytes_are_cut_and_marked()
    {
        var input = Start(o => o.MaxLineBytes = 100);
        await ReadAsync(input);
        Write("app.log", new string('x', 250) + "\nshort\n");
        await ReadAsync(input);
        _time.Advance(TimeSpan.FromSeconds(2));
        await ReadAsync(input);
        Assert.Equal([new string('x', 100), "short"], _sink.Messages);
        Assert.True(_sink.Events[0].Attributes[LineParser.TruncatedAttribute].GetBoolean());
        Assert.False(_sink.Events[1].Attributes.ContainsKey(LineParser.TruncatedAttribute));

        // A long line still being written is cut as soon as it is too long, and its rest skipped up to its newline.
        Append("app.log", new string('y', 150));
        await ReadAsync(input);
        Append("app.log", new string('y', 150) + "\nafter\n");
        await ReadAsync(input);
        _time.Advance(TimeSpan.FromSeconds(2));
        await ReadAsync(input);
        Assert.Equal([new string('x', 100), "short", new string('y', 100), "after"], _sink.Messages);
    }

    [Fact]
    public async Task A_restart_inside_a_cut_line_reads_it_again_rather_than_its_rest_as_a_line()
    {
        var input = Start(o => o.MaxLineBytes = 100);
        await ReadAsync(input);
        Write("app.log", "before\n" + new string('y', 150));
        await ReadAsync(input);
        Assert.Equal(["before", new string('y', 100)], _sink.Messages);
        input.Dispose();

        // The checkpoint stayed at the cut line's start: it is cut again (sent twice), and its rest is no event.
        Append("app.log", new string('z', 50) + "\nafter\n");
        var restarted = Start(o => o.MaxLineBytes = 100);
        await ReadAsync(restarted);
        Assert.Equal(["before", new string('y', 100), new string('y', 100), "after"], _sink.Messages);

        // Once its newline was read, the checkpoint is past it.
        restarted.Dispose();
        Append("app.log", "last\n");
        var again = Start(o => o.MaxLineBytes = 100);
        await ReadAsync(again);
        Assert.Equal("last", _sink.Messages[^1]);
        Assert.Equal(5, _sink.Messages.Count);
    }

    [Fact]
    public async Task Json_and_clef_lines_are_structured_events()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", """
            {"@t":"2026-12-06T09:00:00Z","@mt":"Order {OrderId} placed","OrderId":42,"@l":"Warning"}
            {"timestamp":"2026-12-06T09:00:01Z","level":"error","message":"Disk full","service":"worker","Mount":"/var"}
            {"remote_addr":"10.0.0.1","status":404}
            {"msg":"pino style","time":1733475600000,"level":30}
            {"@t":"not a time","@m":"bad clef"}
            plain line
            """ + "\n");
        await ReadAsync(input);
        _time.Advance(TimeSpan.FromSeconds(2));
        await ReadAsync(input);
        var events = _sink.Events;
        Assert.Equal(6, events.Count);

        Assert.Equal(("Order 42 placed", "Order {OrderId} placed", LogLevels.Warning), (events[0].Message, events[0].MessageTemplate, events[0].Level));
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero), events[0].Timestamp);
        Assert.Equal(42, events[0].Attributes["OrderId"].GetInt32());

        Assert.Equal(("Disk full", LogLevels.Error, "worker"), (events[1].Message, events[1].Level, events[1].Service));
        Assert.Equal("/var", events[1].Attributes["Mount"].GetString());

        // No message: the line is the message, every field a property.
        Assert.Equal("""{"remote_addr":"10.0.0.1","status":404}""", events[2].Message);
        Assert.Equal(404, events[2].Attributes["status"].GetInt32());

        Assert.Equal("pino style", events[3].Message);
        Assert.Equal(30, events[3].Attributes["level"].GetInt32());

        Assert.Equal("""{"@t":"not a time","@m":"bad clef"}""", events[4].Message);
        Assert.Equal("plain line", events[5].Message);
    }

    [Fact]
    public async Task The_plain_format_never_parses_json_and_the_json_format_never_joins_lines()
    {
        var plain = Start(o =>
        {
            o.Name = "plain";
            o.Format = "plain";
            o.Paths = [Path.Combine(Logs, "*.plain")];
        });
        var json = Start(o =>
        {
            o.Name = "json";
            o.Format = "json";
            o.Paths = [Path.Combine(Logs, "*.json")];
        });
        await ReadAsync(plain);
        await ReadAsync(json);
        Write("a.plain", "{\"message\":\"x\"}\n");
        await ReadAsync(plain);
        _time.Advance(TimeSpan.FromSeconds(2));
        await ReadAsync(plain);
        Assert.Equal(["{\"message\":\"x\"}"], _sink.Messages);
        _sink.Clear();

        Write("b.json", "Error\n   at A\n");
        await ReadAsync(json);
        Assert.Equal(["Error", "   at A"], _sink.Messages);
    }

    [Fact]
    public async Task Byte_order_marks_and_utf16_files_are_read()
    {
        var input = Start(o => o.Paths = [Path.Combine(Logs, "*.txt")]);
        var utf16 = Start(o =>
        {
            o.Name = "utf16";
            o.Paths = [Path.Combine(Logs, "*.u16")];
            o.Encoding = "utf-16";
        });
        await ReadAsync(input);
        await ReadAsync(utf16);
        File.WriteAllText(Path.Combine(Logs, "bom.txt"), "héllo\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.WriteAllText(Path.Combine(Logs, "wide.u16"), "wïde 1\r\nwïde 2\r\n", Encoding.Unicode);
        await ReadAsync(input);
        await ReadAsync(utf16);
        Assert.Equal(["héllo", "wïde 1", "wïde 2"], _sink.Messages);
    }

    [Fact]
    public async Task The_inputs_service_properties_and_minimum_level_apply()
    {
        var input = Start(o =>
        {
            o.Service = "shop";
            o.Environment = "prod";
            o.Properties = new Dictionary<string, string> { ["team"] = "payments" };
            o.MinimumLevel = "warning";
        });
        await ReadAsync(input);
        Write("app.log", "INFO dropped\nWARN kept\n{\"message\":\"own\",\"service\":\"other\",\"level\":\"error\",\"team\":\"core\"}\n");
        await ReadAsync(input);
        _time.Advance(TimeSpan.FromSeconds(2));
        await ReadAsync(input);
        Assert.Equal(["WARN kept", "own"], _sink.Messages);
        Assert.Equal(("shop", "prod", "payments"), (_sink.Events[0].Service, _sink.Events[0].Environment, _sink.Events[0].Attributes["team"].GetString()));
        Assert.Equal(("other", "core"), (_sink.Events[1].Service, _sink.Events[1].Attributes["team"].GetString()));
    }

    [Fact]
    public async Task A_file_id_reused_by_a_different_file_is_read_from_its_start()
    {
        var input = Start();
        await ReadAsync(input);
        Write("app.log", "original content\n");
        await ReadAsync(input);
        input.Dispose();

        // As if the file was replaced by another with the same id: same length or longer, different start.
        var state = Path.Combine(State, "app", FileInput.StateFileName);
        var checkpoints = JsonSerializer.Deserialize<FileInput.Checkpoints>(File.ReadAllBytes(state), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(17, checkpoints.Files.Values.Single().Offset);
        File.WriteAllText(Path.Combine(Logs, "app.log"), "replaced content, longer\n");
        var restarted = Start();
        await ReadAsync(restarted);
        Assert.Equal(["original content", "replaced content, longer"], _sink.Messages);
    }

    [Fact]
    public void A_renamed_file_keeps_its_identity()
    {
        Assert.SkipUnless(FileIdentity.Supported, "No file identities on this platform.");
        Write("a.log", "x\n");
        string? before, after;
        using (var handle = File.OpenHandle(Path.Combine(Logs, "a.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            before = FileIdentity.Get(handle);
        }

        File.Move(Path.Combine(Logs, "a.log"), Path.Combine(Logs, "b.log"));
        Write("a.log", "y\n");
        using (var handle = File.OpenHandle(Path.Combine(Logs, "b.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            after = FileIdentity.Get(handle);
        }

        using var other = File.OpenHandle(Path.Combine(Logs, "a.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.NotNull(before);
        Assert.Equal(before, after);
        Assert.NotEqual(before, FileIdentity.Get(other));
    }

    private FileInput Start(Action<InputOptions>? configure = null)
    {
        var options = new InputOptions { Name = "app", Paths = [Path.Combine(Logs, "*.log")] };
        configure?.Invoke(options);
        var settings = Inputs.Settings(options);
        var input = new FileInput(Inputs.Context(settings, Path.Combine(State, settings.Name), _sink, _time));
        input.Load();
        _inputs.Add(input);
        return input;
    }

    private static async Task PollAsync(FileInput input)
    {
        while (await input.PollAsync(Ct))
        {
        }
    }

    /// <summary>Polls, then again past the multi-line timeout, so the last text line is emitted too.</summary>
    private async Task ReadAsync(FileInput input)
    {
        await PollAsync(input);
        _time.Advance(TimeSpan.FromSeconds(2));
        await PollAsync(input);
    }

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(Logs, name), text);

    private void Append(string name, string text)
    {
        using var stream = new FileStream(Path.Combine(Logs, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(Encoding.UTF8.GetBytes(text));
    }
}
