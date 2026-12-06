using System.Text.Json;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Agent;

/// <summary>Where inputs put events: <see cref="WriteAsync"/> returns once they are durably buffered.</summary>
internal interface IEventSink
{
    /// <exception cref="IOException">They couldn't be buffered; none of them is.</exception>
    Task WriteAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken);
}

/// <summary>What an input runs with: its settings, its state folder and <see cref="ShipAsync"/>.</summary>
internal sealed partial class InputContext(
    InputSettings settings, string stateDirectory, string? hostName, IEventSink sink, TimeProvider time, ILogger logger)
{
    private readonly int? _minimumRank = settings.MinimumLevel is { } level ? LogLevels.Rank(level) : null;
    private readonly Dictionary<string, JsonElement> _properties = settings.Options.Properties
        .ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value), StringComparer.Ordinal);

    public InputSettings Settings { get; } = settings;

    public string Name => Settings.Name;

    /// <summary>The input's own folder for checkpoints (created).</summary>
    public string StateDirectory { get; } = Directory.CreateDirectory(stateDirectory).FullName;

    public TimeProvider Time { get; } = time;

    public ILogger Logger { get; } = logger;

    /// <summary>Events dropped here for being below the minimum level.</summary>
    public long Filtered { get; private set; }

    /// <summary>
    /// Adds the input's service, environment, properties and the host name, drops events below its minimum level, and
    /// buffers the rest: returns once they are on disk (retrying while the buffer can't be written), so the input can move
    /// its checkpoint past them. Throws only <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task ShipAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
    {
        var kept = new List<LogEvent>(events.Count);
        foreach (var e in events)
        {
            if (_minimumRank is { } minimum && LogLevels.Rank(e.Level) is { } rank && rank < minimum)
            {
                Filtered++;
                continue;
            }

            kept.Add(Enrich(e));
        }

        if (kept.Count == 0)
        {
            return;
        }

        for (var failures = 1; ; failures++)
        {
            try
            {
                await sink.WriteAsync(kept, cancellationToken);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var delay = RetryBackoff.Delay(failures, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), null);
                LogBufferFailed(Logger, ex, Name, delay);
                await Task.Delay(delay, Time, cancellationToken);
            }
        }
    }

    internal LogEvent Enrich(LogEvent e)
    {
        var service = e.Service ?? Settings.Options.Service;
        var environment = e.Environment ?? Settings.Options.Environment;
        var attributes = e.Attributes;
        if (_properties.Count > 0 && _properties.Keys.Any(k => !e.Attributes.ContainsKey(k)))
        {
            var merged = new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal);
            foreach (var (name, value) in _properties)
            {
                merged.TryAdd(name, value);
            }

            attributes = merged;
        }

        var resource = e.Resource;
        if (hostName is not null && !resource.ContainsKey("host.name"))
        {
            resource = new Dictionary<string, string>(resource, StringComparer.Ordinal) { ["host.name"] = hostName };
        }

        return e with { Service = service, Environment = environment, Attributes = attributes, Resource = resource };
    }

    [LoggerMessage(LogLevel.Warning, "Input {Input}: couldn't buffer events; retrying in {Delay}")]
    private static partial void LogBufferFailed(ILogger logger, Exception ex, string input, TimeSpan delay);
}

/// <summary>Small state files (checkpoints) replaced whole: written to a temporary file, flushed, then renamed over the old one.</summary>
internal static class StateFile
{
    public static void Write(string path, ReadOnlySpan<byte> data)
    {
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The file's contents, or null when there is none.</summary>
    public static byte[]? Read(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
