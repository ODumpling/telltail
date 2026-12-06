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
        var input = new EventLogInput(context);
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
        var restarted = new EventLogInput(Inputs.Context(settings, _folder["state"], sink, TimeProvider.System));
        restarted.Load();
        await restarted.PollAsync(Ct);
        Assert.DoesNotContain(sink.Events, e => e.Message.Contains(marker, StringComparison.Ordinal));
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
