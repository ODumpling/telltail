using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Shipping;

namespace TellTail.Cli;

/// <summary>
/// <c>ingest</c>: reads files or standard input a line at a time, turns lines into events as the agent does
/// (<see cref="LineParser"/>: JSON objects through the server's normalizer, anything else as text) and sends them in
/// batches to <c>/ingest/clef</c>, retrying network failures and busy servers, splitting batches the server finds too large.
/// </summary>
public static class IngestCommand
{
    public const int MaxAttempts = 5;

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
        var apiKey = new Option<string?>("--api-key")
        {
            Description = "API key with the Ingest permission (default: TELLTAIL_API_KEY, then --token when it is an API key)",
        };
        var command = new Command("ingest", "Send log events from files or standard input: JSON, CLEF or plain text lines.")
        {
            files, format, level, properties, multiline, batchSize, apiKey,
        };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var size = parse.GetValue(batchSize);
            if (size is < 1 or > 10_000)
            {
                throw CliException.Usage("--batch-size: use 1-10000.");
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
            var batch = new List<LogEvent>(size);
            foreach (var input in inputs)
            {
                using var stream = Open(host, input);
                using var lines = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var number = 0;
                while (await lines.ReadLineAsync(cancellationToken) is { } line)
                {
                    number++;
                    foreach (var e in reader.Read(line, input, number))
                    {
                        batch.Add(e);
                        if (batch.Count >= size)
                        {
                            await shipper.SendAsync(batch, cancellationToken);
                            batch.Clear();
                        }
                    }
                }

                if (reader.Flush() is { } last)
                {
                    batch.Add(last);
                }
            }

            if (batch.Count > 0)
            {
                await shipper.SendAsync(batch, cancellationToken);
            }

            await host.Error.WriteLineAsync($"Sent {shipper.Sent} event{(shipper.Sent == 1 ? "" : "s")} to {context.Server}.");
            return ExitCodes.Ok;
        });
    }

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

        public async Task SendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                var result = await sender.SendAsync(target, events, cancellationToken);
                switch (result.Outcome)
                {
                    case SendOutcome.Sent:
                        Sent += events.Count;
                        return;
                    case SendOutcome.TooLarge when events.Count > 1:
                        var half = events.Count / 2;
                        await SendAsync([.. events.Take(half)], cancellationToken);
                        await SendAsync([.. events.Skip(half)], cancellationToken);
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

                var wait = RetryBackoff.Delay(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), result.RetryAfter);
                await host.Error.WriteLineAsync($"Sending failed ({result.Error}); retrying in {Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture)} s.");
                await Task.Delay(wait, host.Time, cancellationToken);
            }
        }
    }
}
