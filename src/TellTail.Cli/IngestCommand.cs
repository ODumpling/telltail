using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Shipping;

namespace TellTail.Cli;

/// <summary>
/// <c>ingest</c>: reads files or standard input a line at a time, turns lines into events as the agent does
/// (<see cref="LineParser"/>: JSON objects through the server's normalizer, anything else as text) and sends them in
/// batches to <c>/ingest/clef</c>, retrying network failures and busy servers, splitting batches the server finds too large.
/// A batch is also sent once its first event has waited <c>--flush-interval</c>; on Ctrl+C the events held are sent
/// (for up to <see cref="InterruptGrace"/>) and the command exits with <see cref="ExitCodes.Interrupted"/>.
/// </summary>
public static class IngestCommand
{
    public const int MaxAttempts = 5;

    /// <summary>After Ctrl+C, how long ingest keeps sending the events it holds (then reports those it couldn't send).</summary>
    public static readonly TimeSpan InterruptGrace = TimeSpan.FromSeconds(5);

    public static Command Create(CliHost host, GlobalOptions global)
    {
        var files = new Argument<string[]>("files") { Description = "Files to send, '-' for standard input (default: standard input)", Arity = ArgumentArity.ZeroOrMore };
        var format = new Option<string>("--format")
        {
            Description = "How lines are read: auto (JSON objects as JSON, CLEF when they have @t; other lines as text), json, clef or plain",
            DefaultValueFactory = _ => "auto",
        };
        format.AcceptOnlyFromAmong("auto", "json", "clef", "plain");
        var level = new Option<string?>("--level", "-l") { Description = "Level of text events (default: a level word in the line, else Information)" };
        var properties = new Option<string[]>("--property", "-p") { Description = "Add a property to every event: name=value (repeatable)", AllowMultipleArgumentsPerToken = false };
        var multiline = new Option<bool>("--multiline") { Description = "Join indented and stack trace lines to the text event before them" };
        var batchSize = new Option<int>("--batch-size") { Description = "Events per request", DefaultValueFactory = _ => 1000 };
        var flushInterval = new Option<string>("--flush-interval")
        {
            Description = "Longest an event waits for its batch to fill before it is sent anyway, such as 1s or 0.5s (for slow input, like tail -f)",
            DefaultValueFactory = _ => "1s",
        };
        var apiKey = new Option<string?>("--api-key")
        {
            Description = "API key with the Ingest permission (default: TELLTAIL_API_KEY, then --token when it is an API key)",
        };
        var command = new Command("ingest", "Send log events from files or standard input: JSON, CLEF or plain text lines.")
        {
            files, format, level, properties, multiline, batchSize, flushInterval, apiKey,
        };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var size = parse.GetValue(batchSize);
            if (size is < 1 or > 10_000)
            {
                throw CliException.Usage("--batch-size: use 1-10000.");
            }

            var flush = parse.GetValue(flushInterval)!;
            if (!CliContext.TryParseDuration(flush, out var interval) || interval > TimeSpan.FromHours(1))
            {
                throw CliException.Usage($"--flush-interval: expected a duration up to 1h, such as 1s or 0.5s, not '{flush}'.");
            }

            string? textLevel = null;
            if (parse.GetValue(level) is { Length: > 0 } given)
            {
                textLevel = LogLevels.Normalize(given);
                if (LogLevels.Rank(textLevel) is null)
                {
                    throw CliException.Usage($"--level: expected one of {string.Join(", ", LogLevels.All)}.");
                }
            }

            var added = ParseProperties(parse.GetValue(properties) ?? []);
            var context = CliContext.Resolve(host, global, parse);
            var key = parse.GetValue(apiKey) is { Length: > 0 } k ? k
                : host.GetEnvironmentVariable("TELLTAIL_API_KEY") is { Length: > 0 } env ? env
                : context.Token is { Length: > 0 } token && !AuthCommands.IsAccessToken(token) ? token
                : null;
            var reader = new LineReader(parse.GetValue(format)!, parse.GetValue(multiline), textLevel, added, host.Time);
            var target = new ShippingTarget(ShippingKind.Clef, new Uri(context.Server, "ingest/clef").AbsoluteUri, key, null);
            using var handler = host.CreateHandler();
            using var sender = new ShippingSender(handler, TimeSpan.FromSeconds(60), host.Time, ApiClient.UserAgent);
            var shipper = new Shipper(host, sender, target, key is null && AuthCommands.IsAccessToken(context.Token));

            var inputs = parse.GetValue(files) is { Length: > 0 } paths ? paths : ["-"];
            var run = new IngestRun(host, reader, shipper, size, interval);
            await run.RunAsync(inputs, cancellationToken);
            var sent = $"{shipper.Sent} event{(shipper.Sent == 1 ? "" : "s")}";
            if (run.Unsent is { } unsent)
            {
                await host.Error.WriteLineAsync($"Interrupted: sent {sent} to {context.Server}{(unsent > 0 ? $"; {unsent} not sent" : "")}.");
                return ExitCodes.Interrupted;
            }

            await host.Error.WriteLineAsync($"Sent {sent} to {context.Server}.");
            return ExitCodes.Ok;
        });
    }

    /// <summary>
    /// The read and send loop. Lines come from a background reader through a channel, so the events of a slow input
    /// (<c>tail -f app.log | telltail ingest</c>) are sent within the flush interval rather than once a batch fills, and
    /// Ctrl+C can still send what is held while a read is blocked (a console read can't always be cancelled).
    /// </summary>
    private sealed class IngestRun(CliHost host, LineReader reader, Shipper shipper, int size, TimeSpan interval)
    {
        private readonly List<LogEvent> _batch = new(size);
        private readonly Channel<InputLine> _lines = Channel.CreateBounded<InputLine>(
            new BoundedChannelOptions(Math.Max(size, 256)) { SingleReader = true, SingleWriter = true });

        /// <summary>Set when Ctrl+C stopped the run: the held events that couldn't be sent within <see cref="InterruptGrace"/>.</summary>
        public int? Unsent { get; private set; }

        public async Task RunAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
        {
            using var stopReading = new CancellationTokenSource();
            var reading = Task.Run(() => ReadAsync(inputs, stopReading.Token), CancellationToken.None);
            try
            {
                long? heldSince = null;
                while (true)
                {
                    bool more;
                    if (_batch.Count == 0 && !reader.Holding)
                    {
                        heldSince = null;
                        more = await _lines.Reader.WaitToReadAsync(cancellationToken);
                    }
                    else
                    {
                        // Something is held: send it once it has waited the flush interval, input or not.
                        heldSince ??= host.Time.GetTimestamp();
                        if (await WaitToReadAsync(interval - host.Time.GetElapsedTime(heldSince.Value), cancellationToken) is not { } waited)
                        {
                            await SendHeldAsync(cancellationToken);
                            heldSince = null;
                            continue;
                        }

                        more = waited;
                    }

                    if (!more)
                    {
                        break;
                    }

                    while (_lines.Reader.TryRead(out var line))
                    {
                        Take(line);
                        while (_batch.Count >= size)
                        {
                            await shipper.SendAsync(_batch, size, cancellationToken);
                            heldSince = null;
                        }
                    }
                }

                // A file that couldn't be opened or read.
                await reading;
                await SendHeldAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await stopReading.CancelAsync();
                await SendOnInterruptAsync();
            }
            finally
            {
                // On an error too: the reader mustn't wait on a channel nobody reads.
                await stopReading.CancelAsync();
            }
        }

        // Lines into events; the end of an input (null) ends a --multiline event there.
        private void Take(InputLine line)
        {
            if (line.Text is null)
            {
                if (reader.Flush() is { } last)
                {
                    _batch.Add(last);
                }

                return;
            }

            _batch.AddRange(reader.Read(line.Text, line.Input, line.Number));
        }

        // Everything held, the event --multiline is collecting included, in batches.
        private async Task SendHeldAsync(CancellationToken cancellationToken)
        {
            if (reader.Flush() is { } last)
            {
                _batch.Add(last);
            }

            while (_batch.Count > 0)
            {
                await shipper.SendAsync(_batch, Math.Min(size, _batch.Count), cancellationToken);
            }
        }

        // Ctrl+C: the lines already read and the events held are sent, for at most InterruptGrace.
        private async Task SendOnInterruptAsync()
        {
            // A line that isn't JSON (--format json) isn't sent (and is counted as not sent); the lines after it still are.
            var rejected = 0;
            while (_lines.Reader.TryRead(out var line))
            {
                try
                {
                    Take(line);
                }
                catch (CliException ex)
                {
                    if (rejected++ == 0)
                    {
                        await host.Error.WriteLineAsync($"telltail: {TerminalText.Escape(ex.Message)}");
                    }
                }
            }

            using var grace = new CancellationTokenSource(InterruptGrace, host.Time);
            try
            {
                await SendHeldAsync(grace.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (CliException ex)
            {
                await host.Error.WriteLineAsync($"telltail: {TerminalText.Escape(ex.Message)}");
            }

            Unsent = _batch.Count + rejected;
        }

        // True: lines to read; false: no more input; null: the wait passed first.
        private async Task<bool?> WaitToReadAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            if (wait <= TimeSpan.Zero)
            {
                return null;
            }

            using var timeout = new CancellationTokenSource(wait, host.Time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                return await _lines.Reader.WaitToReadAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private async Task ReadAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
        {
            try
            {
                foreach (var input in inputs)
                {
                    using var stream = Open(host, input);
                    using var lines = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var number = 0;
                    try
                    {
                        while (await lines.ReadLineAsync(cancellationToken) is { } line)
                        {
                            await _lines.Writer.WriteAsync(new InputLine(input, ++number, line), cancellationToken);
                        }
                    }
                    catch (IOException ex)
                    {
                        throw new CliException(ExitCodes.Error, $"Can't read {input}: {ex.Message}");
                    }

                    await _lines.Writer.WriteAsync(new InputLine(input, number, null), cancellationToken);
                }
            }
            finally
            {
                _lines.Writer.TryComplete();
            }
        }
    }

    /// <summary>A line of <see cref="Input"/>; <see cref="Text"/> null marks the end of that input.</summary>
    private readonly record struct InputLine(string Input, int Number, string? Text);

    private static Stream Open(CliHost host, string path)
    {
        if (path == "-")
        {
            return host.OpenStandardInput();
        }

        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.Error, $"Can't read {path}: {ex.Message}");
        }
    }

    /// <summary><c>name=value</c> pairs as string properties.</summary>
    public static IReadOnlyDictionary<string, JsonElement> ParseProperties(IEnumerable<string> pairs)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in pairs)
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var name = equals > 0 ? pair[..equals].Trim() : "";
            if (name.Length == 0 || name.StartsWith('@'))
            {
                throw CliException.Usage($"--property: expected name=value (the name not starting with @), not '{pair}'.");
            }

            result[name] = JsonSerializer.SerializeToElement(pair[(equals + 1)..]);
        }

        return result;
    }

    /// <summary>Lines → events by format; holds back a text event while <c>--multiline</c> may still add lines to it.</summary>
    private sealed class LineReader(
        string format, bool multiline, string? textLevel, IReadOnlyDictionary<string, JsonElement> added, TimeProvider time)
    {
        private StringBuilder? _pending;

        /// <summary>Whether a text event is still being collected (<see cref="Flush"/> returns it).</summary>
        public bool Holding => _pending is not null;

        public IEnumerable<LogEvent> Read(string line, string input, int number)
        {
            if (multiline && format is "auto" or "plain" && _pending is not null && line.Length > 0 && LineParser.Continues(line))
            {
                _pending.Append('\n').Append(line.TrimEnd('\r'));
                yield break;
            }

            if (Flush() is { } previous)
            {
                yield return previous;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                yield break;
            }

            var now = time.GetUtcNow();
            switch (format)
            {
                case "json" or "clef":
                    yield return Decorate(Strict(line, format == "clef", now, input, number));
                    break;
                case "auto" when LineParser.TryJson(line, now) is { } json:
                    yield return Decorate(json);
                    break;
                default:
                    if (multiline)
                    {
                        _pending = new StringBuilder(line.TrimEnd('\r'));
                    }
                    else
                    {
                        yield return Text(line.TrimEnd('\r'), now);
                    }

                    break;
            }
        }

        /// <summary>The text event still being collected, if any.</summary>
        public LogEvent? Flush()
        {
            if (_pending is null)
            {
                return null;
            }

            var text = _pending.ToString();
            _pending = null;
            return Text(text, time.GetUtcNow());
        }

        private LogEvent Text(string text, DateTimeOffset now)
        {
            var e = LineParser.Text(text, now);
            return Decorate(textLevel is null ? e : e with { Level = textLevel });
        }

        private LogEvent Decorate(LogEvent e)
        {
            if (added.Count == 0)
            {
                return e;
            }

            var attributes = new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal);
            foreach (var (name, value) in added)
            {
                attributes[name] = value;
            }

            return e with { Attributes = attributes };
        }

        private static LogEvent Strict(string line, bool clef, DateTimeOffset now, string input, int number)
        {
            var where = $"{(input == "-" ? "standard input" : input)}, line {number.ToString(CultureInfo.InvariantCulture)}";
            try
            {
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 256 });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new CliException(ExitCodes.Invalid, $"{where}: expected a JSON object.");
                }

                return clef ? EventNormalizer.NormalizeClef(document.RootElement, now) : EventNormalizer.NormalizeJson(document.RootElement, now);
            }
            catch (JsonException ex)
            {
                throw new CliException(ExitCodes.Invalid, $"{where}: not JSON ({ex.Message}). Use --format auto or plain for text.");
            }
            catch (InvalidEventException ex)
            {
                throw new CliException(ExitCodes.Invalid, $"{where}: {ex.Message}");
            }
        }
    }

    /// <summary>Sends batches: retries network failures, 408, 429 and 5xx with back-off; halves a batch on 413.</summary>
    private sealed class Shipper(CliHost host, ShippingSender sender, ShippingTarget target, bool accessTokenOnly)
    {
        public long Sent { get; private set; }

        /// <summary>
        /// Sends the first <paramref name="count"/> events of <paramref name="batch"/>, removing each part from it once
        /// sent: when this throws (Ctrl+C included) after a split, <paramref name="batch"/> still holds just what wasn't sent.
        /// </summary>
        public async Task SendAsync(List<LogEvent> batch, int count, CancellationToken cancellationToken)
        {
            var events = batch.GetRange(0, count);
            for (var attempt = 1; ; attempt++)
            {
                var result = await sender.SendAsync(target, events, cancellationToken);
                switch (result.Outcome)
                {
                    case SendOutcome.Sent:
                        batch.RemoveRange(0, count);
                        Sent += count;
                        return;
                    case SendOutcome.TooLarge when count > 1:
                        // The first half is removed once sent, so the second is then at the front.
                        var half = count / 2;
                        await SendAsync(batch, half, cancellationToken);
                        await SendAsync(batch, count - half, cancellationToken);
                        return;
                    case SendOutcome.TooLarge:
                        throw new CliException(ExitCodes.Invalid, $"The server refused an event as too large ({result.Error}).");
                }

                switch (result.Status)
                {
                    case 401 or 403:
                        throw new CliException(
                            ExitCodes.Auth,
                            $"The server refused to take events ({result.Error}).",
                            [accessTokenOnly
                                ? "Ingest takes an API key with the Ingest permission, not an access token: pass --api-key or set TELLTAIL_API_KEY."
                                : "Use an API key with the Ingest permission: --api-key, TELLTAIL_API_KEY, or --token."]);
                    case { } status when status is < 500 and not (408 or 429):
                        throw new CliException(status == 404 ? ExitCodes.NotFound : status < 400 ? ExitCodes.Error : ExitCodes.Invalid, $"The server refused the events ({result.Error}).");
                }

                if (attempt >= MaxAttempts)
                {
                    throw new CliException(ExitCodes.Error, $"Couldn't send events after {MaxAttempts} attempts: {result.Error}. {Sent} sent before.");
                }

                // Up to a minute: as long as a server's ingest rate limit may ask (Retry-After), so one large batch can be waited out.
                var wait = RetryBackoff.Delay(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), result.RetryAfter);
                await host.Error.WriteLineAsync($"Sending failed ({TerminalText.Escape(result.Error)}); retrying in {Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture)} s.");
                await Task.Delay(wait, host.Time, cancellationToken);
            }
        }
    }
}
