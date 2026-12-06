using System.ComponentModel;
using System.Diagnostics;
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
/// Reads the system journal through <c>journalctl -o json --follow</c>, from the saved cursor (<c>cursor</c>, saved once
/// the entries before it are buffered: at-least-once). journalctl is restarted with back-off when it exits.
/// </summary>
internal sealed partial class JournalInput(InputContext context, JournalSource source)
{
    public const string CursorFileName = "cursor";
    private const int MaxBatch = 1_000;

    private string CursorPath => Path.Combine(context.StateDirectory, CursorFileName);

    /// <summary>The journalctl arguments: after <paramref name="cursor"/>, or new entries only (<paramref name="startAtEnd"/>), or all.</summary>
    public static List<string> Arguments(InputOptions options, string? cursor, bool startAtEnd)
    {
        List<string> arguments = ["--output=json", "--follow", "--no-pager", "--quiet"];
        if (!string.IsNullOrWhiteSpace(options.Directory))
        {
            arguments.Add($"--directory={options.Directory.Trim()}");
        }

        if (cursor is not null)
        {
            arguments.Add($"--after-cursor={cursor}");
            arguments.Add("--no-tail");
        }
        else
        {
            arguments.Add(startAtEnd ? "--lines=0" : "--no-tail");
        }

        arguments.AddRange(options.Units.Select(u => $"--unit={u.Trim()}"));
        arguments.AddRange(options.Identifiers.Select(i => $"--identifier={i.Trim()}"));
        arguments.AddRange(options.Matches.Select(m => m.Trim()));
        return arguments;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var cursor = StateFile.Read(CursorPath) is { Length: > 0 } saved ? Encoding.UTF8.GetString(saved).Trim() : null;
        var startAtEnd = context.Settings.StartAtEnd;
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var arguments = Arguments(context.Settings.Options, cursor, startAtEnd);
            string? exit = null;
            var received = false;
            try
            {
                (cursor, received) = await ReadAsync(arguments, cursor, cancellationToken);
                exit = "journalctl exited";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (IOException ex)
            {
                exit = ex.Message;
            }

            // From now on, never skip entries: an end start only applies to the very first run.
            startAtEnd = false;
            failures = received ? 1 : failures + 1;
            var delay = RetryBackoff.Delay(failures, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), null);
            LogRestart(context.Logger, context.Name, exit, delay);
            await Task.Delay(delay, context.Time, cancellationToken);
        }
    }

    /// <summary>Runs journalctl once, buffering its entries and saving the cursor after each batch; returns the last cursor.</summary>
    internal async Task<(string? Cursor, bool Received)> ReadAsync(List<string> arguments, string? cursor, CancellationToken cancellationToken)
    {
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
                    if (e is not null)
                    {
                        batch.Add(e);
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

    [LoggerMessage(LogLevel.Warning, "Input {Input}: journalctl: {Error}")]
    private static partial void LogJournalctlError(ILogger logger, string input, string error);
}
