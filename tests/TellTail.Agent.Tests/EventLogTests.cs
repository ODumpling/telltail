using System.Diagnostics;
using System.Runtime.Versioning;
using TellTail.Agent.Inputs;
using TellTail.Core.Events;

namespace TellTail.Agent.Tests;

/// <summary>The event log input: records mapped to events; on Windows, a real channel read from a bookmark.</summary>
public sealed class EventLogTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData((byte)1, LogLevels.Fatal)]
    [InlineData((byte)2, LogLevels.Error)]
    [InlineData((byte)3, LogLevels.Warning)]
    [InlineData((byte)4, LogLevels.Information)]
    [InlineData((byte)0, LogLevels.Information)]
    [InlineData((byte)5, LogLevels.Debug)]
    [InlineData(null, LogLevels.Information)]
    public void Levels_map(byte? level, string expected) =>
        Assert.Equal(expected, EventLogMapper.ToEvent(Record(level: level), Now).Level);

    [Fact]
    public void Records_map_to_events()
    {
        var created = new DateTime(2026, 12, 6, 9, 30, 0, DateTimeKind.Utc);
        var e = EventLogMapper.ToEvent(Record(level: 2, time: created), Now);
        Assert.Equal("The service stopped unexpectedly.", e.Message);
        Assert.Equal("Service Control Manager", e.Service);
        Assert.Equal(new DateTimeOffset(created), e.Timestamp);
        Assert.Equal(Now, e.IngestedAt);
        Assert.Equal(("web-1", "640"), (e.Resource["host.name"], e.Resource["process.pid"]));
        Assert.Equal(7034, e.Attributes["EventId"].GetInt32());
        Assert.Equal(1234L, e.Attributes["RecordId"].GetInt64());
        Assert.Equal("System", e.Attributes["Channel"].GetString());
        Assert.Equal("0x8080000000000000", e.Attributes["Keywords"].GetString());
        Assert.Equal("S-1-5-18", e.Attributes["UserId"].GetString());
        Assert.Equal("""{"param1":"Print Spooler","Data0":"1"}""", e.Attributes["EventData"].GetRawText());
    }

    [Fact]
    public void Without_a_formatted_message_the_data_values_are_the_message()
    {
        Assert.Equal("Print Spooler 1", EventLogMapper.ToEvent(Record(message: null), Now).Message);
        Assert.Equal("Event 7034 from Service Control Manager", EventLogMapper.ToEvent(Record(message: " ", data: []), Now).Message);
    }

    [Fact]
    public void Event_data_is_read_from_the_record_xml()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><EventID>4625</EventID></System>
              <EventData><Data Name="TargetUserName">bob</Data><Data>unnamed</Data><Binary>0A0B</Binary></EventData>
            </Event>
            """;
        Assert.Equal(
            [new("TargetUserName", "bob"), new(null, "unnamed"), new("Binary", "0A0B")],
            EventLogMapper.DataFromXml(xml));
        const string user = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <UserData><LogFileCleared xmlns="x"><SubjectUserName>admin</SubjectUserName></LogFileCleared></UserData>
            </Event>
            """;
        Assert.Equal([new("SubjectUserName", "admin")], EventLogMapper.DataFromXml(user));
        Assert.Empty(EventLogMapper.DataFromXml("<not xml"));
    }

    [Fact]
    [SupportedOSPlatform("windows")] // Skipped elsewhere.
    public async Task A_real_channel_is_read_after_its_bookmark()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The event log is Windows only.");
        var sink = new CapturingSink();
        var settings = Inputs.Settings(new InputOptions { Name = "events", Channels = ["Application"] }, "eventlog");
        var context = Inputs.Context(settings, _folder["state"], sink, TimeProvider.System);
        var input = new EventLogInput(context, new WindowsEventLogSource());
        input.Load();

        // First run: starts after the newest record.
        await input.PollAsync(Ct);
        Assert.Empty(sink.Events);
        Assert.True(File.Exists(Path.Combine(_folder["state"], EventLogInput.StateFileName)));

        var marker = $"telltail-agent-test-{Guid.NewGuid():N}";
        try
        {
            // A source that exists everywhere; writing needs no admin rights once it is registered.
            using var log = new EventLog("Application") { Source = ".NET Runtime" };
            log.WriteEntry(marker, EventLogEntryType.Warning, 1000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.SecurityException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Assert.Skip($"Can't write to the Application log here: {ex.Message}");
        }

        await Wait.UntilAsync(
            () =>
            {
                input.PollAsync(Ct).GetAwaiter().GetResult();
                return sink.Events.Any(e => e.Message.Contains(marker, StringComparison.Ordinal) || e.Attributes["EventData"].GetRawText().Contains(marker, StringComparison.Ordinal));
            },
            "the record written was read");
        var e = sink.Events.Single(e => e.Message.Contains(marker, StringComparison.Ordinal) || e.Attributes["EventData"].GetRawText().Contains(marker, StringComparison.Ordinal));
        Assert.Equal((".NET Runtime", LogLevels.Warning), (e.Service, e.Level));
        Assert.Equal("Application", e.Attributes["Channel"].GetString());
        Assert.Equal(Environment.MachineName, e.Resource["host.name"], ignoreCase: true);

        // A restart reads on from the saved bookmark: nothing again.
        sink.Clear();
        var restarted = new EventLogInput(Inputs.Context(settings, _folder["state"], sink, TimeProvider.System), new WindowsEventLogSource());
        restarted.Load();
        await restarted.PollAsync(Ct);
        Assert.DoesNotContain(sink.Events, e => e.Message.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    [SupportedOSPlatform("windows")] // Skipped elsewhere.
    public async Task A_real_channel_with_nothing_selected_yet_reads_the_first_record_selected_later()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The event log is Windows only.");
        var sink = new CapturingSink();
        var eventId = Random.Shared.Next(40_000, 60_000);
        var settings = Inputs.Settings(
            new InputOptions { Name = "events", Channels = ["Application"], Query = $"*[System[Provider[@Name='.NET Runtime'] and EventID={eventId}]]" },
            "eventlog");
        var input = new EventLogInput(Inputs.Context(settings, _folder["state"], sink, TimeProvider.System), new WindowsEventLogSource());
        input.Load();
        await input.PollAsync(Ct);
        var marker = $"telltail-agent-test-{Guid.NewGuid():N}";
        try
        {
            using var log = new EventLog("Application") { Source = ".NET Runtime" };
            log.WriteEntry(marker, EventLogEntryType.Information, eventId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.SecurityException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Assert.Skip($"Can't write to the Application log here: {ex.Message}");
        }

        // Later polls don't jump to the newest record: the one written after the first poll is read.
        await Wait.UntilAsync(
            () =>
            {
                input.PollAsync(Ct).GetAwaiter().GetResult();
                return sink.Events.Any(e => e.Attributes["EventData"].GetRawText().Contains(marker, StringComparison.Ordinal) || e.Message.Contains(marker, StringComparison.Ordinal));
            },
            "the record written after the first poll was read");
    }

    [Fact]
    [SupportedOSPlatform("windows")] // Skipped elsewhere.
    public async Task A_real_channel_read_from_a_bookmark_past_its_newest_record_is_read_from_its_start()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The event log is Windows only.");
        var source = new WindowsEventLogSource();
        if (source.NewestRecordId("Application") is not { } newest || source.Newest("Application", "*") is not { } bookmark)
        {
            Assert.Skip("The Application log is empty.");
            return;
        }

        // As after a clear: a bookmark (and record id) far past the newest record. The query selects one record, so
        // reading from the start is quick.
        const long past = 999_999_999;
        var stale = bookmark.Bookmark.Replace($"RecordId='{bookmark.RecordId}'", $"RecordId='{past}'", StringComparison.Ordinal);
        Assert.Contains($"RecordId='{past}'", stale, StringComparison.Ordinal);
        Directory.CreateDirectory(_folder["state"]);
        File.WriteAllText(
            Path.Combine(_folder["state"], EventLogInput.StateFileName),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, EventLogInput.ChannelState> { ["Application"] = new() { Bookmark = stale, RecordId = past } }));
        var sink = new CapturingSink();
        var settings = Inputs.Settings(new InputOptions { Name = "events", Channels = ["Application"], Query = $"*[System[EventRecordID={newest}]]" }, "eventlog");
        var input = new EventLogInput(Inputs.Context(settings, _folder["state"], sink, TimeProvider.System), source);
        input.Load();
        await input.PollAsync(Ct);
        var e = Assert.Single(sink.Events);
        Assert.Equal(newest, e.Attributes["RecordId"].GetInt64());
    }

    [Fact]
    public async Task A_channel_empty_on_its_first_poll_is_read_from_its_start_afterwards()
    {
        var log = new FakeEventLog();
        var input = Input(log);
        await input.PollAsync(Ct);
        Assert.Empty(_sink.Events);

        log.Write("Application", "arrived later");
        await input.PollAsync(Ct);
        Assert.Equal(["arrived later"], _sink.Messages);

        // Also after a restart: the channel was saved as started.
        log.Write("Application", "while stopped");
        _sink.Clear();
        var restarted = Input(log, load: true);
        await restarted.PollAsync(Ct);
        Assert.Equal(["while stopped"], _sink.Messages);
    }

    [Fact]
    public async Task A_channel_whose_query_selects_nothing_yet_is_started_once()
    {
        var log = new FakeEventLog();
        log.Write("Application", "unselected 1", eventId: 1);
        var input = Input(log, query: "id=2");
        await input.PollAsync(Ct);

        // Saved as started (no bookmark yet) before anything was selected; a restart doesn't start it again.
        var restarted = Input(log, query: "id=2", load: true);
        log.Write("Application", "unselected 2", eventId: 1);
        log.Write("Application", "selected", eventId: 2);
        await restarted.PollAsync(Ct);
        Assert.Equal(["selected"], _sink.Messages);
        Assert.Equal(1, log.NewestCalls);
    }

    [Fact]
    public async Task Existing_records_are_skipped_on_the_first_poll_and_a_cleared_log_is_read_from_its_start()
    {
        // A bookmark the reader refuses after a clear.
        var log = new FakeEventLog { ClearsBreakBookmarks = true };
        log.Write("Application", "old");
        var input = Input(log);
        await input.PollAsync(Ct);
        Assert.Empty(_sink.Events);
        log.Write("Application", "new");
        await input.PollAsync(Ct);
        Assert.Equal(["new"], _sink.Messages);

        // Cleared: the bookmark is no longer usable, and what the log holds now is read from its start (not its end).
        log.Clear("Application");
        log.Write("Application", "after clear 1");
        log.Write("Application", "after clear 2");
        await input.PollAsync(Ct);
        Assert.Equal(["new", "after clear 1", "after clear 2"], _sink.Messages);

        // Cleared and empty: still read from the start once records arrive.
        log.Clear("Application");
        await input.PollAsync(Ct);
        log.Write("Application", "after second clear");
        await input.PollAsync(Ct);
        Assert.Equal("after second clear", _sink.Messages[^1]);
    }

    [Fact]
    public async Task A_bookmark_past_the_newest_record_means_the_log_was_cleared()
    {
        // As on Windows: after a clear, reading after the old bookmark (record 4) reads nothing; record numbers start again.
        var log = new FakeEventLog();
        log.Write("Application", "old 1");
        log.Write("Application", "old 2");
        log.Write("Application", "old 3");
        var input = Input(log);
        await input.PollAsync(Ct);
        log.Write("Application", "new");
        await input.PollAsync(Ct);
        Assert.Equal(["new"], _sink.Messages);

        log.Clear("Application");
        log.Write("Application", "after clear 1");
        log.Write("Application", "after clear 2");
        await input.PollAsync(Ct);
        Assert.Equal(["new", "after clear 1", "after clear 2"], _sink.Messages);

        // The record id is saved with the bookmark: a restart sees a clear too, also of a log still empty.
        log.Write("Application", "3");
        log.Write("Application", "4");
        await input.PollAsync(Ct);
        log.Clear("Application");
        _sink.Clear();
        var restarted = Input(log, load: true);
        await restarted.PollAsync(Ct);
        log.Write("Application", "after second clear");
        await restarted.PollAsync(Ct);
        Assert.Equal(["after second clear"], _sink.Messages);

        // A bookmark at the newest record is just nothing new.
        await restarted.PollAsync(Ct);
        Assert.Equal(["after second clear"], _sink.Messages);
    }

    private readonly CapturingSink _sink = new();

    private EventLogInput Input(FakeEventLog log, string? query = null, bool load = true)
    {
        var settings = Inputs.Settings(new InputOptions { Name = "events", Channels = ["Application"], Query = query }, "eventlog");
        var input = new EventLogInput(Inputs.Context(settings with { Unsupported = null }, _folder["fake"], _sink, TimeProvider.System), log);
        if (load)
        {
            input.Load();
        }

        return input;
    }

    /// <summary>
    /// Channels in memory: records numbered per channel, from 1 again after a clear; a bookmark is
    /// "&lt;clears&gt;:&lt;number&gt;". As on Windows, reading after a bookmark from before a clear reads after its number;
    /// <see cref="ClearsBreakBookmarks"/> makes it unusable instead. A query "id=N" selects event id N.
    /// </summary>
    private sealed class FakeEventLog : EventLogSource
    {
        public bool ClearsBreakBookmarks { get; init; }

        private readonly Dictionary<string, (int Clears, int Next, List<(int Number, int EventId, string Message)> Records)> _channels = [];

        public int NewestCalls { get; private set; }

        public void Write(string channel, string message, int eventId = 1)
        {
            var c = Channel(channel);
            c.Records.Add((c.Next, eventId, message));
            _channels[channel] = c with { Next = c.Next + 1 };
        }

        public void Clear(string channel)
        {
            var c = Channel(channel);
            _channels[channel] = (c.Clears + 1, 1, []);
        }

        public override (string Bookmark, long? RecordId)? Newest(string channel, string query)
        {
            NewestCalls++;
            var c = Channel(channel);
            return c.Records.LastOrDefault(r => Selects(query, r.EventId)) is { Message: not null } r ? ($"{c.Clears}:{r.Number}", r.Number) : null;
        }

        public override long? NewestRecordId(string channel) => Channel(channel).Records.Count > 0 ? Channel(channel).Records[^1].Number : null;

        public override IEventLogReader? Open(string channel, string query, string? bookmark)
        {
            var c = Channel(channel);
            var after = 0;
            if (bookmark is not null)
            {
                var parts = bookmark.Split(':');
                if (ClearsBreakBookmarks && int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture) != c.Clears)
                {
                    return null;
                }

                after = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            }

            return new Reader(new Queue<(int, int, string)>(c.Records.Where(r => r.Number > after && Selects(query, r.EventId))), channel, c.Clears);
        }

        private static bool Selects(string query, int eventId) => query == "*" || query == $"id={eventId}";

        private (int Clears, int Next, List<(int Number, int EventId, string Message)> Records) Channel(string name) =>
            _channels.TryGetValue(name, out var c) ? c : _channels[name] = (0, 1, []);

        private sealed class Reader(Queue<(int Number, int EventId, string Message)> records, string channel, int clears) : IEventLogReader
        {
            public (EventLogRecordData Record, string Bookmark)? Next() =>
                records.TryDequeue(out var r)
                    ? (new EventLogRecordData(channel, r.Number, r.EventId, 4, "Test", "web-1", null, null, null, null, null, r.Message, null, []), $"{clears}:{r.Number}")
                    : null;

            public void Dispose()
            {
            }
        }
    }

    private static EventLogRecordData Record(byte? level = 4, DateTime? time = null, string? message = "The service stopped unexpectedly.", List<KeyValuePair<string?, string?>>? data = null) => new(
        "System",
        1234,
        7034,
        level,
        "Service Control Manager",
        "web-1",
        640,
        12,
        0,
        unchecked((long)0x8080000000000000),
        time,
        message,
        "S-1-5-18",
        data ?? [new("param1", "Print Spooler"), new(null, "1")]);
}
