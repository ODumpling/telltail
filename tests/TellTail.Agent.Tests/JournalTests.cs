using System.Runtime.CompilerServices;
using TellTail.Agent.Inputs;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Agent.Tests;

/// <summary>
/// The journal input: entries as <c>journalctl -o json</c> writes them (captured), mapped to events; the journalctl
/// arguments; the cursor saved once entries are buffered and used on the next start.
/// </summary>
public sealed class JournalTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();
    private readonly CapturingSink _sink = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Fixture => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "journal.jsonl"));

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Entries_map_to_events()
    {
        var (e, cursor) = JournalParser.Parse(Fixture[0], Now);
        Assert.Equal("s=8f2b;i=1a01;b=5c1d;m=2f1a;t=62a7c;x=11", cursor);
        Assert.NotNull(e);
        Assert.Equal("connect() failed (111: Connection refused) while connecting to upstream", e.Message);
        Assert.Equal(LogLevels.Error, e.Level);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1733475600123).AddTicks(4560), e.Timestamp);
        Assert.Equal("nginx", e.Service);
        Assert.Equal(("web-1", "812"), (e.Resource["host.name"], e.Resource["process.pid"]));
        Assert.Equal("nginx.service", e.Attributes["_SYSTEMD_UNIT"].GetString());
        Assert.Equal("3", e.Attributes["PRIORITY"].GetString());
        Assert.Equal("/usr/sbin/nginx", e.Attributes["_EXE"].GetString());
        Assert.False(e.Attributes.ContainsKey("MESSAGE"));
        Assert.False(e.Attributes.ContainsKey("__CURSOR"));
        Assert.False(e.Attributes.ContainsKey("__MONOTONIC_TIMESTAMP"));
        Assert.False(e.Attributes.ContainsKey("_HOSTNAME"));
        Assert.Equal(Now, e.IngestedAt);
    }

    [Fact]
    public void Binary_messages_repeated_fields_and_missing_fields_are_handled()
    {
        var kernel = JournalParser.Parse(Fixture[1], Now).Event!;
        Assert.Equal("eth0: link up\0\uFFFD", kernel.Message);
        Assert.Equal(LogLevels.Information, kernel.Level);
        Assert.Equal("kernel", kernel.Service);
        Assert.False(kernel.Resource.ContainsKey("process.pid"));

        // A scope isn't a service: the identifier names it. The time the program logged wins over the journal's.
        var ssh = JournalParser.Parse(Fixture[2], Now).Event!;
        Assert.Equal("sshd", ssh.Service);
        Assert.Equal(LogLevels.Information, ssh.Level);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1733475602), ssh.Timestamp);
        Assert.Equal("""["blue","green"]""", ssh.Attributes["TAG"].GetRawText());

        var cron = JournalParser.Parse(Fixture[3], Now).Event!;
        Assert.Equal(("cron", LogLevels.Information), (cron.Service, cron.Level));

        Assert.Equal((null, null), JournalParser.Parse(Fixture[4], Now));
    }

    [Fact]
    public void Fields_are_bounded()
    {
        var fields = string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"F{i}\":\"{new string('v', i == 0 ? 20_000 : 1)}\""));
        var e = JournalParser.Parse($$"""{"MESSAGE":"m",{{fields}}}""", Now).Event!;
        Assert.Equal(JournalParser.MaxFields, e.Attributes.Count);
        Assert.Equal(JournalParser.MaxValueChars, e.Attributes["F0"].GetString()!.Length);
    }

    [Fact]
    public void A_message_journalctl_left_out_is_empty_and_marked_and_long_messages_arrive_whole()
    {
        var omitted = JournalParser.Parse("""{"__CURSOR":"s=1;i=9","MESSAGE":null,"_COMM":"app"}""", Now).Event!;
        Assert.Equal("", omitted.Message);
        Assert.True(omitted.Attributes[LineParser.TruncatedAttribute].GetBoolean());
        Assert.True(JournalParser.MessageOmitted(omitted));

        // What --all prints for a stack trace over journalctl's 4 KiB threshold.
        var trace = "System.Exception: boom\n" + string.Concat(Enumerable.Repeat("   at Shop.Pay() in Pay.cs:line 10\n", 150));
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["__CURSOR"] = "s=1;i=a", ["MESSAGE"] = trace });
        Assert.True(trace.Length > 5 * 1024);
        var whole = JournalParser.Parse(json, Now).Event!;
        Assert.Equal(trace, whole.Message);
        Assert.False(whole.Attributes.ContainsKey(LineParser.TruncatedAttribute));
        Assert.False(JournalParser.MessageOmitted(whole));
    }

    [Fact]
    public void Arguments_follow_from_the_position_and_add_filters()
    {
        var options = new InputOptions
        {
            Units = ["nginx.service", "ssh"],
            Identifiers = ["kernel"],
            Matches = ["_TRANSPORT=kernel", "+", "PRIORITY=3"],
            Directory = "/host/journal",
        };
        Assert.Equal(
            ["--output=json", "--all", "--follow", "--no-pager", "--quiet", "--no-tail", "--directory=/host/journal",
             "--after-cursor=s=1;i=2", "--unit=nginx.service", "--unit=ssh", "--identifier=kernel", "_TRANSPORT=kernel", "+", "PRIORITY=3"],
            JournalInput.Arguments(options, "s=1;i=2"));
        Assert.Contains("--since=@1733475600", JournalInput.Arguments(new InputOptions(), "@1733475600"));

        // A start marker (the whole journal's newest entry, maybe not selected): from it, not after it.
        var fromMarker = JournalInput.Arguments(options, "marker:s=1;i=2");
        Assert.Contains("--cursor=s=1;i=2", fromMarker);
        Assert.DoesNotContain(fromMarker, a => a.StartsWith("--after-cursor", StringComparison.Ordinal));
        var all = JournalInput.Arguments(new InputOptions(), null);
        Assert.Contains("--no-tail", all);
        Assert.DoesNotContain(all, a => a.StartsWith("--after-cursor", StringComparison.Ordinal) || a.StartsWith("--since", StringComparison.Ordinal));

        // The newest entry of the whole journal: no filters, no follow.
        Assert.Equal(
            ["--output=json", "--all", "--lines=1", "--no-pager", "--quiet", "--directory=/host/journal"],
            JournalInput.NewestArguments(options));
    }

    [Fact]
    public async Task The_cursor_is_saved_after_the_entries_are_buffered_and_used_after_a_restart()
    {
        var journal = new FakeJournal(Fixture);
        var input = Input(journal);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var run = input.RunAsync(stop.Token);
            await Wait.UntilAsync(() => journal.Calls.Count >= 3, "journalctl restarted after it exited");
            await stop.CancelAsync();
            await Stopped(run);
        }

        // An end start first takes the newest entry's cursor, then follows after it.
        Assert.Equal(JournalInput.NewestArguments(new InputOptions()), journal.Calls[0]);
        Assert.Contains("--cursor=s=8f2b;i=1a00", journal.Calls[1]);
        Assert.Contains("--after-cursor=s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", journal.Calls[2]);
        Assert.Equal(
            ["connect() failed (111: Connection refused) while connecting to upstream", "eth0: link up\0\uFFFD", "Accepted publickey for deploy", "no priority, no unit"],
            _sink.Messages);
        Assert.Equal("s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", File.ReadAllText(CursorFile));
        Assert.All(_sink.Events, e => Assert.Equal("web-1", e.Resource["host.name"]));

        // A new input (an agent restart) starts after the saved cursor.
        var restarted = new FakeJournal([], newest: null);
        var again = Input(restarted);
        using var stopAgain = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var second = again.RunAsync(stopAgain.Token);
        await Wait.UntilAsync(() => restarted.Calls.Count >= 1, "journalctl started");
        await stopAgain.CancelAsync();
        await Stopped(second);
        Assert.Contains("--after-cursor=s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", restarted.Calls[0]);
    }

    [Fact]
    public async Task An_end_start_saves_its_position_first_so_restarts_before_the_first_entry_neither_replay_nor_skip()
    {
        // journalctl exits before any entry arrives, again and again: every restart follows after the same cursor.
        var journal = new FakeJournal([]);
        var input = Input(journal);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var run = input.RunAsync(stop.Token);
            await Wait.UntilAsync(() => journal.Calls.Count >= 3, "journalctl restarted twice");
            await stop.CancelAsync();
            await Stopped(run);
        }

        Assert.Single(journal.Calls, c => c.Contains("--lines=1"));
        Assert.All(journal.Calls.Skip(1), c => Assert.Contains("--cursor=s=8f2b;i=1a00", c));
        Assert.Equal("marker:s=8f2b;i=1a00", File.ReadAllText(CursorFile));

        // An agent restart too, without asking for the newest entry again.
        var restarted = new FakeJournal([]);
        var again = Input(restarted);
        using var stopAgain = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var second = again.RunAsync(stopAgain.Token);
        await Wait.UntilAsync(() => restarted.Calls.Count >= 1, "journalctl started");
        await stopAgain.CancelAsync();
        await Stopped(second);
        Assert.DoesNotContain(restarted.Calls, c => c.Contains("--lines=1"));
        Assert.Contains("--cursor=s=8f2b;i=1a00", restarted.Calls[0]);
    }

    [Fact]
    public async Task Following_from_the_start_marker_drops_the_marker_entry_only()
    {
        // The filters select the marker entry: journalctl --cursor prints it first; it was before the start.
        const string marker = """{"__CURSOR":"s=8f2b;i=1a00","MESSAGE":"before"}""";
        var journal = new FakeJournal([marker, .. Fixture]);
        var (cursor, received) = await Wait.EndedAsync(Input(journal).ReadAsync(JournalInput.Arguments(new InputOptions(), "marker:s=8f2b;i=1a00"), "marker:s=8f2b;i=1a00", Ct), "reading journalctl's output");
        Assert.True(received);
        Assert.Contains("--cursor=s=8f2b;i=1a00", journal.Calls[0]);
        Assert.DoesNotContain("before", _sink.Messages);
        Assert.Equal(4, _sink.Messages.Count);
        Assert.Equal("s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", cursor);

        // A cursor saved from the output is followed after, and the next restart no longer drops anything.
        Assert.Contains("--after-cursor=s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", JournalInput.Arguments(new InputOptions(), File.ReadAllText(CursorFile)));
    }

    [Fact]
    public async Task Following_from_a_start_marker_the_filters_dont_select_drops_nothing()
    {
        // The first entry printed is after the marker (the filters skip it): it, and all after it, are read.
        var journal = new FakeJournal(Fixture);
        var (cursor, _) = await Wait.EndedAsync(Input(journal).ReadAsync(JournalInput.Arguments(new InputOptions { Units = ["nginx.service"] }, "marker:s=8f2b;i=1a00"), "marker:s=8f2b;i=1a00", Ct), "reading journalctl's output");
        Assert.Equal(
            ["connect() failed (111: Connection refused) while connecting to upstream", "eth0: link up\0�", "Accepted publickey for deploy", "no priority, no unit"],
            _sink.Messages);
        Assert.Equal("s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", cursor);
    }

    [Fact]
    public async Task A_start_marker_read_alone_stays_the_position()
    {
        var journal = new FakeJournal(["""{"__CURSOR":"s=8f2b;i=1a00","MESSAGE":"before"}"""]);
        var (cursor, _) = await Wait.EndedAsync(Input(journal).ReadAsync(JournalInput.Arguments(new InputOptions(), "marker:s=8f2b;i=1a00"), "marker:s=8f2b;i=1a00", Ct), "reading journalctl's output");
        Assert.Empty(_sink.Events);
        Assert.Equal("marker:s=8f2b;i=1a00", cursor);
        Assert.False(File.Exists(CursorFile));
    }

    [Fact]
    public async Task An_end_start_on_an_empty_journal_follows_from_the_start_time()
    {
        var time = new ManualTime(Now);
        var journal = new FakeJournal([], newest: null);
        var input = Input(journal, time);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var run = input.RunAsync(stop.Token);
            await Wait.UntilAsync(() => journal.Calls.Count >= 2, "journalctl followed");
            await stop.CancelAsync();
            await Stopped(run);
        }

        Assert.Contains($"--since=@{Now.ToUnixTimeSeconds()}", journal.Calls[1]);
        Assert.Equal($"@{Now.ToUnixTimeSeconds()}", File.ReadAllText(CursorFile));
    }

    [Fact]
    public async Task A_beginning_start_reads_the_whole_journal()
    {
        var journal = new FakeJournal([]);
        var settings = Inputs.Settings(new InputOptions { Name = "journal", StartAt = "beginning" }, "journal") with { Unsupported = null };
        var input = new JournalInput(Inputs.Context(settings, Path.Combine(_folder.Path, "state"), _sink, TimeProvider.System), journal);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = input.RunAsync(stop.Token);
        await Wait.UntilAsync(() => journal.Calls.Count >= 1, "journalctl started");
        await stop.CancelAsync();
        await Stopped(run);
        Assert.Equal(JournalInput.Arguments(new InputOptions(), null), journal.Calls[0]);
    }

    [Fact]
    public async Task Entries_not_buffered_leave_the_cursor_where_it_was()
    {
        _sink.Fail = true;
        var journal = new FakeJournal(Fixture);
        var input = Input(journal);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.EndedAsync(input.ReadAsync(JournalInput.Arguments(new InputOptions(), null), null, stop.Token), "reading journalctl's output"));
        Assert.False(File.Exists(CursorFile));
    }

    [Fact]
    public async Task Cancellation_while_following_the_journal_cancels_the_input()
    {
        var following = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = new FakeJournal([]) { Following = following };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = Input(journal).RunAsync(stop.Token);
        await Wait.EndedAsync(following.Task, "starting the journal follow");
        await stop.CancelAsync();
        await Stopped(run);
    }

    [Fact]
    public async Task A_journalctl_that_cant_start_is_retried()
    {
        var journal = new FakeJournal([]) { StartError = "Can't run journalctl: not found" };
        var input = Input(journal);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = input.RunAsync(stop.Token);
        await Wait.UntilAsync(() => journal.Calls.Count >= 2, "retried");
        await stop.CancelAsync();
        await Stopped(run);
    }

    private static async Task Stopped(Task run)
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.EndedAsync(run, "the input"));
        Assert.True(run.IsCanceled);
    }

    private string CursorFile => Path.Combine(_folder.Path, "state", JournalInput.CursorFileName);

    private JournalInput Input(JournalSource source, TimeProvider? time = null)
    {
        var settings = Inputs.Settings(new InputOptions { Name = "journal" }, "journal") with { Unsupported = null };
        return new JournalInput(Inputs.Context(settings, Path.Combine(_folder.Path, "state"), _sink, time ?? TimeProvider.System), source);
    }

    /// <summary>
    /// Plays captured journalctl output once (the first follow), then exits; asked for the newest entry (no
    /// <c>--follow</c>), prints <paramref name="newest"/>.
    /// </summary>
    private sealed class FakeJournal(string[] lines, string? newest = """{"__CURSOR":"s=8f2b;i=1a00","MESSAGE":"before"}""") : JournalSource
    {
        private int _follows;

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public TaskCompletionSource? Following { get; init; }

        public string? StartError { get; init; }

        public override async IAsyncEnumerable<string> ReadAsync(
            IReadOnlyList<string> arguments, Action<string> error, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add([.. arguments]);
            }

            if (StartError is not null)
            {
                throw new IOException(StartError);
            }

            if (!arguments.Contains("--follow"))
            {
                if (newest is not null)
                {
                    yield return newest;
                }

                yield break;
            }

            foreach (var line in Interlocked.Increment(ref _follows) == 1 ? lines : [])
            {
                await Task.Yield();
                yield return line;
            }

            if (Following is not null)
            {
                Following.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            error("journalctl: exiting");
        }
    }
}

