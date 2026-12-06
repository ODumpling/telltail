using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Agent.Inputs;

/// <summary>Lines of <c>journalctl</c>'s output (tests replace it).</summary>
internal abstract class JournalSource
{
    /// <summary>The lines journalctl writes to its output, until it exits; <paramref name="error"/> gets its error output.</summary>
    /// <exception cref="IOException">journalctl couldn't be started.</exception>
    public abstract IAsyncEnumerable<string> ReadAsync(IReadOnlyList<string> arguments, Action<string> error, CancellationToken cancellationToken);
}

/// <summary>Runs the journalctl program.</summary>
internal sealed class JournalctlSource(string program) : JournalSource
{
    public override async IAsyncEnumerable<string> ReadAsync(
        IReadOnlyList<string> arguments, Action<string> error, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new IOException($"{program} didn't start.");
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"Can't run {program}: {ex.Message}", ex);
        }

        using (process)
        {
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    error(e.Data);
                }
            };
            process.BeginErrorReadLine();
            await using var kill = cancellationToken.Register(() => Kill(process));
            try
            {
                while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
                {
                    yield return line;
                }
            }
            finally
            {
                Kill(process);
            }
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }
}

/// <summary>
/// Reads the system journal through <c>journalctl -o json --all --follow</c>, from the saved position (<c>cursor</c>: the
/// last entry buffered, saved once the entries before it are: at-least-once). journalctl is restarted with back-off when it
/// exits.
/// </summary>
/// <remarks>
/// <para>
/// With <c>StartAt=end</c>, the very first start saves the journal's newest entry's cursor as a start marker (or, for an
/// empty journal, the start time as <c>@&lt;unix seconds&gt;</c>) before reading anything, so a restart before the first
/// entry arrives (of journalctl or of the agent) reads on from there: it neither reads the whole journal nor skips entries
/// written meanwhile.
/// </para>
/// <para>
/// The marker is the newest entry of the whole journal, which the input's filters may not select; journalctl before systemd
/// 255 then skips the first selected entry after it with <c>--after-cursor</c>. So a marker is followed with
/// <c>--cursor</c> (from the marker itself), dropping the marker entry if it is read. Cursors saved from journalctl's
/// output are of selected entries: those are followed with <c>--after-cursor</c>.
/// </para>
/// </remarks>
internal sealed partial class JournalInput(InputContext context, JournalSource source)
{
    public const string CursorFileName = "cursor";

    /// <summary>Prefix of a saved start marker (see the remarks), as opposed to a cursor from journalctl's output.</summary>
    public const string MarkerPrefix = "marker:";

    private const int MaxBatch = 1_000;

    private string CursorPath => Path.Combine(context.StateDirectory, CursorFileName);

    /// <summary>Entries whose message journalctl left out (a <c>null</c> <c>MESSAGE</c>).</summary>
    public long MessagesOmitted { get; private set; }

    /// <summary>
    /// The journalctl arguments that follow the journal from <paramref name="position"/>: after a cursor, from a start
    /// marker (<see cref="MarkerPrefix"/>), or since <c>@&lt;unix seconds&gt;</c>; from the journal's start when null.
    /// </summary>
    public static List<string> Arguments(InputOptions options, string? position)
    {
        // --all: fields over 4 KiB (a stack trace) are null otherwise. --no-tail: --follow alone starts at the last 10 entries.
        List<string> arguments = ["--output=json", "--all", "--follow", "--no-pager", "--quiet", "--no-tail"];
        AddDirectory(arguments, options);
        if (position is not null)
        {
            arguments.Add(
                position.StartsWith('@') ? $"--since={position}"
                : position.StartsWith(MarkerPrefix, StringComparison.Ordinal) ? $"--cursor={position[MarkerPrefix.Length..]}"
                : $"--after-cursor={position}");
        }

        arguments.AddRange(options.Units.Select(u => $"--unit={u.Trim()}"));
        arguments.AddRange(options.Identifiers.Select(i => $"--identifier={i.Trim()}"));
        arguments.AddRange(options.Matches.Select(m => m.Trim()));
        return arguments;
    }

    /// <summary>
    /// The journalctl arguments that print the journal's newest entry, whatever the input's filters: its cursor is a
    /// position in the whole journal.
    /// </summary>
    public static List<string> NewestArguments(InputOptions options)
    {
        List<string> arguments = ["--output=json", "--all", "--lines=1", "--no-pager", "--quiet"];
        AddDirectory(arguments, options);
        return arguments;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var position = StateFile.Read(CursorPath) is { Length: > 0 } saved && Encoding.UTF8.GetString(saved).Trim() is { Length: > 0 } text
            ? text
            : null;
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            string? exit;
            var received = false;
            try
            {
                if (position is null && context.Settings.StartAtEnd)
                {
                    // Saved before reading: from now on, never the whole journal and never past what is written meanwhile.
                    position = await StartPositionAsync(cancellationToken);
                    StateFile.Write(CursorPath, Encoding.UTF8.GetBytes(position));
                }

                (position, received) = await ReadAsync(Arguments(context.Settings.Options, position), position, cancellationToken);
                exit = "journalctl exited";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                exit = ex.Message;
            }

            failures = received ? 1 : failures + 1;
            var delay = RetryBackoff.Delay(failures, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), null);
            LogRestart(context.Logger, context.Name, exit, delay);
            await Task.Delay(delay, context.Time, cancellationToken);
        }
    }

    /// <summary>
    /// Where an end start begins: the journal's newest entry's cursor as a start marker, or now (<c>@&lt;unix
    /// seconds&gt;</c>) when it has none.
    /// </summary>
    /// <exception cref="IOException">journalctl couldn't be run.</exception>
    internal async Task<string> StartPositionAsync(CancellationToken cancellationToken)
    {
        var now = context.Time.GetUtcNow();
        string? cursor = null;
        await foreach (var line in source.ReadAsync(NewestArguments(context.Settings.Options), e => LogJournalctlError(context.Logger, context.Name, e), cancellationToken))
        {
            cursor = JournalParser.Parse(line, now).Cursor ?? cursor;
        }

        return cursor is null ? "@" + now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) : MarkerPrefix + cursor;
    }

    private static void AddDirectory(List<string> arguments, InputOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Directory))
        {
            arguments.Add($"--directory={options.Directory.Trim()}");
        }
    }

    /// <summary>
    /// Runs journalctl once from <paramref name="cursor"/> (the saved position), buffering its entries and saving the cursor
    /// after each batch; returns the last position. From a start marker, the marker entry is dropped.
    /// </summary>
    internal async Task<(string? Cursor, bool Received)> ReadAsync(List<string> arguments, string? cursor, CancellationToken cancellationToken)
    {
        var marker = cursor is not null && cursor.StartsWith(MarkerPrefix, StringComparison.Ordinal) ? cursor[MarkerPrefix.Length..] : null;
        var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(10 * MaxBatch) { SingleReader = true, SingleWriter = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pump = Task.Run(
            async () =>
            {
                try
                {
                    await foreach (var line in source.ReadAsync(arguments, e => LogJournalctlError(context.Logger, context.Name, e), stop.Token))
                    {
                        await lines.Writer.WriteAsync(line, stop.Token);
                    }

                    lines.Writer.TryComplete();
                }
                catch (Exception ex)
                {
                    lines.Writer.TryComplete(ex);
                }
            },
            CancellationToken.None);

        var received = false;
        try
        {
            var batch = new List<LogEvent>();
            while (await lines.Reader.WaitToReadAsync(cancellationToken))
            {
                string? last = null;
                var now = context.Time.GetUtcNow();
                while (batch.Count < MaxBatch && lines.Reader.TryRead(out var line))
                {
                    var (e, entryCursor) = JournalParser.Parse(line, now);
                    if (marker is not null && entryCursor is not null)
                    {
                        // --cursor starts at the marker, which was read before: only the first entry can be it (when
                        // the filters select it).
                        var isMarker = entryCursor == marker;
                        marker = null;
                        if (isMarker)
                        {
                            continue;
                        }
                    }

                    if (e is not null)
                    {
                        batch.Add(e);
                        if (JournalParser.MessageOmitted(e) && MessagesOmitted++ == 0)
                        {
                            LogMessageOmitted(context.Logger, context.Name);
                        }
                    }

                    last = entryCursor ?? last;
                }

                received = true;
                await context.ShipAsync(batch, cancellationToken);
                batch.Clear();
                if (last is not null && last != cursor)
                {
                    cursor = last;
                    StateFile.Write(CursorPath, Encoding.UTF8.GetBytes(cursor));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not IOException)
        {
            // journalctl's output failed (the reader rethrows how the pump completed).
            throw new IOException(ex.Message, ex);
        }
        finally
        {
            await stop.CancelAsync();
            await pump;
        }

        return (cursor, received);
    }

    [LoggerMessage(LogLevel.Warning, "Input {Input}: {Reason}; restarting journalctl in {Delay}")]
    private static partial void LogRestart(ILogger logger, string input, string? reason, TimeSpan delay);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: journalctl left out an entry's message; it arrives empty, with log.truncated (logged once)")]
    private static partial void LogMessageOmitted(ILogger logger, string input);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: journalctl: {Error}")]
    private static partial void LogJournalctlError(ILogger logger, string input, string error);
}
