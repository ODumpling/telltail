using System.Runtime.CompilerServices;
using TellTail.Agent.Inputs;
using TellTail.Core.Events;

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
    public void Arguments_follow_from_the_cursor_or_the_start_setting_and_add_filters()
    {
        var options = new InputOptions
        {
            Units = ["nginx.service", "ssh"],
            Identifiers = ["kernel"],
            Matches = ["_TRANSPORT=kernel", "+", "PRIORITY=3"],
            Directory = "/host/journal",
        };
        Assert.Equal(
            ["--output=json", "--follow", "--no-pager", "--quiet", "--directory=/host/journal", "--lines=0",
             "--unit=nginx.service", "--unit=ssh", "--identifier=kernel", "_TRANSPORT=kernel", "+", "PRIORITY=3"],
            JournalInput.Arguments(options, null, startAtEnd: true));
        Assert.Contains("--no-tail", JournalInput.Arguments(new InputOptions(), null, startAtEnd: false));
        var resumed = JournalInput.Arguments(new InputOptions(), "s=1;i=2", startAtEnd: true);
        Assert.Contains("--after-cursor=s=1;i=2", resumed);
        Assert.Contains("--no-tail", resumed);
        Assert.DoesNotContain("--lines=0", resumed);
    }

    [Fact]
    public async Task The_cursor_is_saved_after_the_entries_are_buffered_and_used_after_a_restart()
    {
        var journal = new FakeJournal(Fixture);
        var input = Input(journal);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var run = input.RunAsync(stop.Token);
            await Wait.UntilAsync(() => journal.Calls.Count >= 2, "journalctl restarted after it exited");
            await stop.CancelAsync();
            await Stopped(run);
        }

        Assert.Contains("--lines=0", journal.Calls[0]);
        Assert.Contains("--after-cursor=s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", journal.Calls[1]);
        Assert.Equal(
            ["connect() failed (111: Connection refused) while connecting to upstream", "eth0: link up\0\uFFFD", "Accepted publickey for deploy", "no priority, no unit"],
            _sink.Messages);
        Assert.Equal("s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", File.ReadAllText(Path.Combine(_folder.Path, "state", JournalInput.CursorFileName)));
        Assert.All(_sink.Events, e => Assert.Equal("web-1", e.Resource["host.name"]));

        // A new input (an agent restart) starts after the saved cursor.
        var restarted = new FakeJournal([]);
        var again = Input(restarted);
        using var stopAgain = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var second = again.RunAsync(stopAgain.Token);
        await Wait.UntilAsync(() => restarted.Calls.Count >= 1, "journalctl started");
        await stopAgain.CancelAsync();
        await Stopped(second);
        Assert.Contains("--after-cursor=s=8f2b;i=1a04;b=5c1d;m=2f1d;t=62a7f;x=14", restarted.Calls[0]);
    }

    [Fact]
    public async Task Entries_not_buffered_leave_the_cursor_where_it_was()
    {
        _sink.Fail = true;
        var journal = new FakeJournal(Fixture);
        var input = Input(journal);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => input.ReadAsync(JournalInput.Arguments(new InputOptions(), null, false), null, stop.Token));
        Assert.False(File.Exists(Path.Combine(_folder.Path, "state", JournalInput.CursorFileName)));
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

    private static async Task Stopped(Task run) => await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

    private JournalInput Input(JournalSource source)
    {
        var settings = Inputs.Settings(new InputOptions { Name = "journal" }, "journal") with { Unsupported = null };
        return new JournalInput(Inputs.Context(settings, Path.Combine(_folder.Path, "state"), _sink, TimeProvider.System), source);
    }

    /// <summary>Plays captured journalctl output once per start, then exits.</summary>
    private sealed class FakeJournal(string[] lines) : JournalSource
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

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

            foreach (var line in Calls.Count == 1 ? lines : [])
            {
                await Task.Yield();
                yield return line;
            }

            error("journalctl: exiting");
        }
    }
}

