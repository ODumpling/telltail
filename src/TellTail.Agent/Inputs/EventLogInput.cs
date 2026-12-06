using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Xml;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Syslog;
using TellTail.Shipping;

namespace TellTail.Agent.Inputs;

/// <summary>An event log record, as <see cref="EventLogMapper"/> maps it (tests build them by hand).</summary>
/// <param name="Data">The record's event data: names (null when unnamed) and values.</param>
internal sealed record EventLogRecordData(
    string Channel,
    long? RecordId,
    int EventId,
    byte? Level,
    string? ProviderName,
    string? MachineName,
    int? ProcessId,
    int? ThreadId,
    int? Task,
    long? Keywords,
    DateTime? TimeCreated,
    string? Message,
    string? UserId,
    IReadOnlyList<KeyValuePair<string?, string?>> Data);

/// <summary>Maps event log records to events.</summary>
/// <remarks>
/// Level 1 (Critical) → Fatal, 2 → Error, 3 → Warning, 4 and 0 → Information, 5 (Verbose) → Debug. The provider →
/// <c>@Service</c>, the computer → <c>host.name</c>, the process id → <c>process.pid</c> (resource). The message is the
/// record's formatted description, else its data values. Properties: <c>EventId</c>, <c>RecordId</c>, <c>Channel</c>,
/// <c>Task</c>, <c>Keywords</c> (hex), <c>ThreadId</c>, <c>UserId</c> (SID) and <c>EventData</c> (an object of the named
/// data values; unnamed ones as <c>Data0</c>, <c>Data1</c>, ...).
/// </remarks>
internal static class EventLogMapper
{
    public const int MaxData = 64;
    private const int MaxValueChars = 8 * 1024;

    public static LogEvent ToEvent(EventLogRecordData record, DateTimeOffset now)
    {
        var level = record.Level switch
        {
            1 => LogLevels.Fatal,
            2 => LogLevels.Error,
            3 => LogLevels.Warning,
            5 => LogLevels.Debug,
            _ => LogLevels.Information,
        };

        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        var unnamed = 0;
        foreach (var (name, value) in record.Data.Take(MaxData))
        {
            data[string.IsNullOrEmpty(name) ? $"Data{unnamed++}" : name] = Bound(value ?? "");
        }

        var message = string.IsNullOrWhiteSpace(record.Message)
            ? data.Count > 0
                ? string.Join(" ", data.Values.Where(v => v.Length > 0))
                : $"Event {record.EventId.ToString(CultureInfo.InvariantCulture)}{(record.ProviderName is null ? "" : $" from {record.ProviderName}")}"
            : record.Message.TrimEnd();

        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["EventId"] = JsonSerializer.SerializeToElement(record.EventId),
            ["Channel"] = JsonSerializer.SerializeToElement(record.Channel),
        };
        Add(attributes, "RecordId", record.RecordId);
        Add(attributes, "Task", record.Task);
        Add(attributes, "ThreadId", record.ThreadId);
        if (record.Keywords is { } keywords)
        {
            attributes["Keywords"] = JsonSerializer.SerializeToElement($"0x{keywords:x16}");
        }

        if (record.UserId is not null)
        {
            attributes["UserId"] = JsonSerializer.SerializeToElement(record.UserId);
        }

        if (data.Count > 0)
        {
            attributes["EventData"] = JsonSerializer.SerializeToElement(data);
        }

        var resource = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(record.MachineName))
        {
            resource[SyslogParser.HostResource] = record.MachineName;
        }

        if (record.ProcessId is { } pid)
        {
            resource[SyslogParser.ProcessIdResource] = pid.ToString(CultureInfo.InvariantCulture);
        }

        var timestamp = record.TimeCreated is { } created
            ? new DateTimeOffset(created.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(created, DateTimeKind.Local) : created).ToUniversalTime()
            : now.ToUniversalTime();
        return new LogEvent
        {
            Id = Guid.CreateVersion7(timestamp),
            Timestamp = timestamp,
            IngestedAt = now.ToUniversalTime(),
            Level = level,
            MessageTemplate = message,
            Message = message,
            TemplateHash = MessageTemplates.Hash(message),
            Service = string.IsNullOrEmpty(record.ProviderName) ? null : record.ProviderName,
            Attributes = attributes,
            Resource = resource,
        };
    }

    /// <summary>The named (or unnamed) values of a record's <c>EventData</c> or <c>UserData</c>, from its XML.</summary>
    public static List<KeyValuePair<string?, string?>> DataFromXml(string xml)
    {
        var result = new List<KeyValuePair<string?, string?>>();
        try
        {
            var document = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                document.Load(reader);
            }

            if (document.DocumentElement is not { } root)
            {
                return result;
            }

            foreach (XmlNode section in root.ChildNodes)
            {
                if (section.LocalName == "EventData")
                {
                    foreach (XmlNode item in section.ChildNodes)
                    {
                        if (item.LocalName is "Data" or "Binary")
                        {
                            result.Add(new(item.Attributes?["Name"]?.Value ?? (item.LocalName == "Binary" ? "Binary" : null), item.InnerText));
                        }
                    }
                }
                else if (section.LocalName == "UserData" && section.FirstChild is { } user)
                {
                    foreach (XmlNode item in user.ChildNodes)
                    {
                        if (item.NodeType == XmlNodeType.Element)
                        {
                            result.Add(new(item.LocalName, item.InnerText));
                        }
                    }
                }
            }
        }
        catch (XmlException)
        {
        }

        return result;
    }

    private static void Add<T>(Dictionary<string, JsonElement> attributes, string name, T? value)
        where T : struct
    {
        if (value is { } v)
        {
            attributes[name] = JsonSerializer.SerializeToElement(v);
        }
    }

    private static string Bound(string text) => text.Length > MaxValueChars ? text[..MaxValueChars] : text;
}

/// <summary>A reader of one channel's records, in order, each with the bookmark that resumes after it.</summary>
internal interface IEventLogReader : IDisposable
{
    /// <summary>The next record, or null at the end for now.</summary>
    (EventLogRecordData Record, string Bookmark)? Next();
}

/// <summary>Event log channels (tests replace them). Failures throw <see cref="EventLogException"/>, <see cref="UnauthorizedAccessException"/> or <see cref="IOException"/>.</summary>
internal abstract class EventLogSource
{
    /// <summary>
    /// The bookmark and record id of the newest record <paramref name="query"/> selects in <paramref name="channel"/>;
    /// null when it selects none.
    /// </summary>
    public abstract (string Bookmark, long? RecordId)? Newest(string channel, string query);

    /// <summary>The record id of <paramref name="channel"/>'s newest record, whatever it is; null when it is empty.</summary>
    public abstract long? NewestRecordId(string channel);

    /// <summary>
    /// The records <paramref name="query"/> selects in <paramref name="channel"/>, after <paramref name="bookmark"/> (from
    /// the start when null); null when the bookmark can't be used. A bookmark past the newest record (the log was cleared)
    /// may also just read nothing.
    /// </summary>
    public abstract IEventLogReader? Open(string channel, string query, string? bookmark);
}

/// <summary>The Windows event log.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsEventLogSource : EventLogSource
{
    public override (string Bookmark, long? RecordId)? Newest(string channel, string query)
    {
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query) { ReverseDirection = true }) { BatchSize = 1 };
        using var record = reader.ReadEvent();
        return record is null ? null : (record.Bookmark.BookmarkXml, record.RecordId);
    }

    public override long? NewestRecordId(string channel)
    {
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, "*") { ReverseDirection = true }) { BatchSize = 1 };
        using var record = reader.ReadEvent();
        return record?.RecordId;
    }

    public override IEventLogReader? Open(string channel, string query, string? bookmark)
    {
        var eventQuery = new EventLogQuery(channel, PathType.LogName, query);
        if (bookmark is null)
        {
            return new Reader(channel, new EventLogReader(eventQuery));
        }

        try
        {
            return new Reader(channel, new EventLogReader(eventQuery, new EventBookmark(bookmark)));
        }
        catch (EventLogException ex) when (ex is not EventLogNotFoundException)
        {
            return null;
        }
    }

    internal static EventLogRecordData Read(string channel, EventRecord record)
    {
        string? message;
        try
        {
            message = record.FormatDescription();
        }
        catch (EventLogException)
        {
            // No message resources for the provider here.
            message = null;
        }

        List<KeyValuePair<string?, string?>> data;
        try
        {
            data = EventLogMapper.DataFromXml(record.ToXml());
        }
        catch (EventLogException)
        {
            data = record.Properties.Select(p => new KeyValuePair<string?, string?>(null, Convert.ToString(p.Value, CultureInfo.InvariantCulture))).ToList();
        }

        return new EventLogRecordData(
            record.LogName ?? channel,
            record.RecordId,
            record.Id,
            record.Level,
            record.ProviderName,
            record.MachineName,
            record.ProcessId,
            record.ThreadId,
            record.Task,
            record.Keywords,
            record.TimeCreated,
            message,
            record.UserId?.Value,
            data);
    }

    private sealed class Reader(string channel, EventLogReader reader) : IEventLogReader
    {
        public (EventLogRecordData Record, string Bookmark)? Next()
        {
            using var record = reader.ReadEvent();
            return record is null ? null : (Read(channel, record), record.Bookmark.BookmarkXml);
        }

        public void Dispose() => reader.Dispose();
    }
}

/// <summary>
/// Reads event log channels: every <see cref="InputOptions.PollInterval"/> each channel is read from its bookmark
/// (<c>bookmarks.json</c>, saved once the records before it are buffered: at-least-once) through the input's XPath query.
/// </summary>
/// <remarks>
/// <para>
/// A channel is started once: on its first poll (with <c>StartAt=end</c>) its bookmark is set to the newest record the
/// query selects, or none when there is none yet, and the channel is saved as started. From then on it is read on from its
/// bookmark, or from its start without one (nothing selected yet, or the log was cleared): records are never skipped.
/// </para>
/// <para>
/// A cleared log numbers its records from 1 again, and reading after a bookmark past its newest record reads nothing. So
/// the bookmark's record id is saved with it, and when a read finds nothing new, a bookmark past the channel's newest
/// record (any record, not just those the query selects) means the log was cleared: it is read from its start.
/// </para>
/// </remarks>
internal sealed partial class EventLogInput(InputContext context, EventLogSource source)
{
    public const string StateFileName = "bookmarks.json";
    private const int MaxBatch = 500;

    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _retryAt = new(StringComparer.OrdinalIgnoreCase);
    private bool _startAtEnd = context.Settings.StartAtEnd;

    /// <summary>A started channel, as saved: where it reads on (null: from its start).</summary>
    internal sealed class ChannelState
    {
        public string? Bookmark { get; set; }

        /// <summary>The record id of <see cref="Bookmark"/>'s record (to tell when the log was cleared).</summary>
        public long? RecordId { get; set; }
    }

    private string StatePath => Path.Combine(context.StateDirectory, StateFileName);

    private string Query => string.IsNullOrWhiteSpace(context.Settings.Options.Query) ? "*" : context.Settings.Options.Query;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Load();
        while (!cancellationToken.IsCancellationRequested)
        {
            await PollAsync(cancellationToken);
            await Task.Delay(context.Settings.Options.PollInterval, context.Time, cancellationToken);
        }
    }

    internal void Load()
    {
        if (StateFile.Read(StatePath) is { } data)
        {
            try
            {
                foreach (var (channel, state) in JsonSerializer.Deserialize<Dictionary<string, ChannelState>>(data) ?? [])
                {
                    _channels[channel] = state ?? new ChannelState();
                }
            }
            catch (JsonException ex)
            {
                // Rather sent twice than skipped.
                LogStateDamaged(context.Logger, ex, context.Name, StatePath);
                _channels.Clear();
                _startAtEnd = false;
            }
        }
    }

    /// <summary>Reads what's new in every channel (until none has more).</summary>
    internal async Task PollAsync(CancellationToken cancellationToken)
    {
        foreach (var channel in context.Settings.Options.Channels.Select(c => c.Trim()))
        {
            var now = context.Time.GetUtcNow();
            if (_retryAt.TryGetValue(channel, out var retryAt) && now < retryAt)
            {
                continue;
            }

            try
            {
                while (await ReadChannelAsync(channel, cancellationToken))
                {
                }

                if (_failures.Remove(channel))
                {
                    _retryAt.Remove(channel);
                    LogRecovered(context.Logger, context.Name, channel);
                }
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or IOException)
            {
                var failures = _failures[channel] = _failures.GetValueOrDefault(channel) + 1;
                var delay = RetryBackoff.Delay(failures, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), null);
                _retryAt[channel] = now + delay;
                LogChannelFailed(context.Logger, context.Name, channel, ex.Message, delay);
            }
        }
    }

    /// <summary>Reads and buffers up to one batch of <paramref name="channel"/>; true when there may be more.</summary>
    private async Task<bool> ReadChannelAsync(string channel, CancellationToken cancellationToken)
    {
        if (!_channels.TryGetValue(channel, out var state))
        {
            // First poll: start after the newest record (none: at the start), and remember that it started.
            var newest = _startAtEnd ? source.Newest(channel, Query) : null;
            state = new ChannelState { Bookmark = newest?.Bookmark, RecordId = newest?.RecordId };
            _channels[channel] = state;
            Save();
        }

        var reader = source.Open(channel, Query, state.Bookmark);
        if (reader is null)
        {
            // The bookmark can't be used: cleared.
            Cleared(channel, state);
            reader = source.Open(channel, Query, null) ?? throw new IOException($"Channel {channel} can't be read from its start.");
        }

        var events = new List<LogEvent>();
        (string Bookmark, long? RecordId)? last = null;
        var now = context.Time.GetUtcNow();
        using (reader)
        {
            while (events.Count < MaxBatch && reader.Next() is { } next)
            {
                events.Add(EventLogMapper.ToEvent(next.Record, now));
                last = (next.Bookmark, next.Record.RecordId);
            }
        }

        if (last is null)
        {
            if (state.Bookmark is not null && state.RecordId is { } recordId && (source.NewestRecordId(channel) is not { } newestId || newestId < recordId))
            {
                // Its bookmark is past the newest record: cleared (and read again from its start).
                Cleared(channel, state);
                return true;
            }

            return false;
        }

        await context.ShipAsync(events, cancellationToken);
        (state.Bookmark, state.RecordId) = last.Value;
        Save();
        return events.Count == MaxBatch;
    }

    /// <summary>The channel was cleared: everything in it now is new.</summary>
    private void Cleared(string channel, ChannelState state)
    {
        LogBookmarkLost(context.Logger, context.Name, channel);
        (state.Bookmark, state.RecordId) = (null, null);
        Save();
    }

    private void Save() => StateFile.Write(StatePath, JsonSerializer.SerializeToUtf8Bytes(_channels));

    [LoggerMessage(LogLevel.Warning, "Input {Input}: reading channel {Channel} failed ({Error}); retrying in {Delay}")]
    private static partial void LogChannelFailed(ILogger logger, string input, string channel, string error, TimeSpan delay);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: the bookmark of channel {Channel} can't be used (the log was cleared?); reading it from its start")]
    private static partial void LogBookmarkLost(ILogger logger, string input, string channel);

    [LoggerMessage(LogLevel.Information, "Input {Input}: reading channel {Channel} again")]
    private static partial void LogRecovered(ILogger logger, string input, string channel);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: bookmarks in {Path} are damaged; reading channels from their start")]
    private static partial void LogStateDamaged(ILogger logger, Exception ex, string input, string path);
}
