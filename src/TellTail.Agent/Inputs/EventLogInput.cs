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

/// <summary>
/// Reads Windows event log channels: every <see cref="InputOptions.PollInterval"/> each channel is read from its bookmark
/// (<c>bookmarks.json</c>, saved once the records before it are buffered: at-least-once) through the input's XPath query.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class EventLogInput(InputContext context)
{
    public const string StateFileName = "bookmarks.json";
    private const int MaxBatch = 500;

    private readonly Dictionary<string, string> _bookmarks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _retryAt = new(StringComparer.OrdinalIgnoreCase);
    private bool _startAtEnd = context.Settings.StartAtEnd;

    private string StatePath => Path.Combine(context.StateDirectory, StateFileName);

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
                foreach (var (channel, bookmark) in JsonSerializer.Deserialize<Dictionary<string, string>>(data) ?? [])
                {
                    _bookmarks[channel] = bookmark;
                }
            }
            catch (JsonException ex)
            {
                LogStateDamaged(context.Logger, ex, context.Name, StatePath);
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
        var query = new EventLogQuery(channel, PathType.LogName, string.IsNullOrWhiteSpace(context.Settings.Options.Query) ? "*" : context.Settings.Options.Query);
        if (!_bookmarks.TryGetValue(channel, out var saved))
        {
            if (_startAtEnd)
            {
                // First run: start after the newest record (or at the start of an empty channel).
                query.ReverseDirection = true;
                using var newest = new EventLogReader(query);
                using var record = newest.ReadEvent();
                if (record is not null)
                {
                    Save(channel, record.Bookmark);
                    return false;
                }

                query.ReverseDirection = false;
            }
        }

        using var reader = Open(channel, query, saved);
        var events = new List<LogEvent>();
        EventBookmark? last = null;
        var now = context.Time.GetUtcNow();
        while (events.Count < MaxBatch)
        {
            using var record = reader.ReadEvent();
            if (record is null)
            {
                break;
            }

            events.Add(EventLogMapper.ToEvent(Read(channel, record), now));
            last = record.Bookmark;
        }

        if (last is null)
        {
            return false;
        }

        await context.ShipAsync(events, cancellationToken);
        Save(channel, last);
        return events.Count == MaxBatch;
    }

    /// <summary>A reader after <paramref name="saved"/>; from the start when the bookmark can't be used (the log was cleared).</summary>
    private EventLogReader Open(string channel, EventLogQuery query, string? saved)
    {
        if (saved is not null)
        {
            try
            {
                return new EventLogReader(query, new EventBookmark(saved));
            }
            catch (EventLogException ex) when (ex is not EventLogNotFoundException)
            {
                LogBookmarkLost(context.Logger, context.Name, channel, ex.Message);
                _bookmarks.Remove(channel);
            }
        }

        return new EventLogReader(query);
    }

    private void Save(string channel, EventBookmark bookmark)
    {
        _bookmarks[channel] = bookmark.BookmarkXml;
        StateFile.Write(StatePath, JsonSerializer.SerializeToUtf8Bytes(_bookmarks));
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

    [LoggerMessage(LogLevel.Warning, "Input {Input}: reading channel {Channel} failed ({Error}); retrying in {Delay}")]
    private static partial void LogChannelFailed(ILogger logger, string input, string channel, string error, TimeSpan delay);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: the bookmark of channel {Channel} can't be used ({Error}); reading it from its start")]
    private static partial void LogBookmarkLost(ILogger logger, string input, string channel, string error);

    [LoggerMessage(LogLevel.Information, "Input {Input}: reading channel {Channel} again")]
    private static partial void LogRecovered(ILogger logger, string input, string channel);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: bookmarks in {Path} are damaged; reading channels from their start")]
    private static partial void LogStateDamaged(ILogger logger, Exception ex, string input, string path);
}
