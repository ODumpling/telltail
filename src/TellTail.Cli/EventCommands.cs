using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using TellTail.Shipping;

namespace TellTail.Cli;

/// <summary><c>search</c>, <c>tail</c> and <c>query</c>.</summary>
public static class EventCommands
{
    public static Command Search(CliHost host, GlobalOptions global)
    {
        var filter = FilterArgument("A TQL filter, such as \"@Level = 'Error' and Service = 'api'\" (default: all events)");
        var limit = new Option<int>("--limit", "-n") { Description = "Most events to show, newest first; 0 for all", DefaultValueFactory = _ => 100 };
        var signals = SignalsOption();
        var output = CliApp.OutputOption("text", "json", "csv", "clef");
        var columns = ColumnsOption();
        var relevance = new Option<bool>("--relevance")
        {
            Description = $"Best matches of the filter's word searches (search '...') first, in one page of at most {RelevanceLimit}: ranked among the newest {RelevanceCandidates:N0} that match",
        };
        var range = new TimeRangeOptions();
        var command = new Command("search", "Search events, newest first: as text, JSON lines, CSV or CLEF.") { filter, limit, signals, output, columns, relevance };
        range.AddTo(command);
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var max = parse.GetValue(limit);
            if (max < 0)
            {
                throw CliException.Usage("--limit: use 0 (all) or more.");
            }

            var ranked = parse.GetValue(relevance);
            if (ranked)
            {
                if (max > RelevanceLimit)
                {
                    throw CliException.Usage($"--relevance shows at most {RelevanceLimit} events: use --limit {RelevanceLimit} or less.");
                }

                max = max == 0 ? RelevanceLimit : max;
            }

            var context = CliContext.Resolve(host, global, parse);
            var (from, to) = range.Resolve(parse, host.Time.GetUtcNow());
            var writer = new EventOutput(host.Out, parse.GetValue(output)!, ParseColumns(parse.GetValue(columns)));
            var signalIds = CliContext.ParseSignals(parse.GetValue(signals));
            using var api = context.Api();
            var shown = 0;
            string? after = null;
            do
            {
                var size = ranked ? max : max == 0 ? host.SearchPageSize : Math.Min(host.SearchPageSize, max - shown);
                var path = ApiClient.WithQuery(
                    "api/events",
                    ("filter", parse.GetValue(filter)),
                    ("from", from is { } f ? ApiClient.Format(f) : null),
                    ("to", to is { } t ? ApiClient.Format(t) : null),
                    ("limit", size.ToString(CultureInfo.InvariantCulture)),
                    ("after", after),
                    ("signals", signalIds is null ? null : string.Join(',', signalIds)),
                    ("order", ranked ? "relevance" : null));
                var page = await api.GetJsonAsync(path, cancellationToken);
                foreach (var e in page.GetProperty("events").EnumerateArray())
                {
                    writer.Write(e);
                    shown++;
                }

                await host.Out.FlushAsync(cancellationToken);
                after = page.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            }
            while (after is not null && (max == 0 || shown < max));

            return ExitCodes.Ok;
        });
    }

    // The most events the server ranks by relevance, and returns of them in its one page (EventEndpoints).
    private const int RelevanceCandidates = 10_000;
    private const int RelevanceLimit = 1000;

    public static Command Tail(CliHost host, GlobalOptions global)
    {
        var filter = FilterArgument("A TQL filter (default: all events)");
        var signals = SignalsOption();
        var output = CliApp.OutputOption("text", "json", "csv", "clef");
        var columns = ColumnsOption();
        var command = new Command("tail", "Show events as they arrive, until Ctrl+C; reconnects when the connection drops.") { filter, signals, output, columns };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var context = CliContext.Resolve(host, global, parse);
            var writer = new EventOutput(host.Out, parse.GetValue(output)!, ParseColumns(parse.GetValue(columns)));
            var signalIds = CliContext.ParseSignals(parse.GetValue(signals));
            var url = new Uri(context.Server, "hubs/tail");
            var failures = 0;
            var connected = false;
            while (true)
            {
                string lost;
                try
                {
                    await using var connection = new HubConnectionBuilder()
                        .WithUrl(url, options =>
                        {
                            options.Headers["User-Agent"] = ApiClient.UserAgent;

                            // Negotiate and the HTTP transports go through the CLI's own handler: no redirects (they would carry
                            // the token elsewhere), default certificate checks. WebSockets never follow redirects either.
                            options.HttpMessageHandlerFactory = _ => host.CreateHandler();
                            if (context.Token is { Length: > 0 } token)
                            {
                                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                            }

                            host.ConfigureHub?.Invoke(options);
                        })
                        .Build();
                    await connection.StartAsync(cancellationToken);
                    if (failures > 0)
                    {
                        await host.Error.WriteLineAsync("Reconnected; events that arrived meanwhile aren't shown (use `telltail search`).");
                    }

                    connected = true;
                    failures = 0;
                    await foreach (var batch in connection.StreamAsync<JsonElement>("Tail", parse.GetValue(filter), signalIds, cancellationToken))
                    {
                        foreach (var e in batch.GetProperty("events").EnumerateArray())
                        {
                            writer.Write(e);
                        }

                        await host.Out.FlushAsync(cancellationToken);
                        if (batch.TryGetProperty("dropped", out var dropped) && dropped.GetInt64() > 0)
                        {
                            await host.Error.WriteLineAsync($"({dropped.GetInt64()} events skipped: the server's buffer filled up)");
                        }
                    }

                    // The server ended the stream: it is shutting down, or the credential no longer holds (checked on reconnect).
                    lost = "the server ended the stream";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return ExitCodes.Ok;
                }
                catch (HubException ex)
                {
                    throw new CliException(ExitCodes.Invalid, ex.Message);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new CliException(
                        ExitCodes.Auth,
                        ex.StatusCode == HttpStatusCode.Unauthorized
                            ? "Live tail: not signed in, or the token is invalid, expired or revoked. Run `telltail login`."
                            : "Live tail: your role or key isn't allowed to read events.");
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException
                    or System.Net.WebSockets.WebSocketException or TimeoutException)
                {
                    if (!connected)
                    {
                        throw new CliException(ExitCodes.Error, $"Live tail: can't connect to {url}: {ex.Message}");
                    }

                    // Network trouble, a restarting server, or a connection closed under the stream.
                    lost = ex.Message;
                }

                failures++;
                var wait = RetryBackoff.Delay(failures, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), null);
                await host.Error.WriteLineAsync(
                    $"Live tail connection lost ({TerminalText.Escape(lost)}); retrying in {Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture)} s.");
                try
                {
                    await Task.Delay(wait, host.Time, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return ExitCodes.Ok;
                }
            }
        });
    }

    public static Command Query(CliHost host, GlobalOptions global)
    {
        var text = new Argument<string>("query") { Description = "A TQL aggregate or piped query, such as \"select count(*) group by @Level\" or \"@Level = 'Error' | stats count(*) by @Service\"" };
        var limit = new Option<int?>("--limit", "-n") { Description = "Most rows (default: the query's limit, else the server's)" };
        var signals = SignalsOption();
        var output = CliApp.OutputOption("table", "json", "csv");
        var range = new TimeRangeOptions();
        var command = new Command("query", "Run an aggregate query (select ... group by ...) or piped query (filter | stats ...) and show the rows.") { text, limit, signals, output };
        range.AddTo(command);
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var context = CliContext.Resolve(host, global, parse);
            var (from, to) = range.Resolve(parse, host.Time.GetUtcNow());
            var body = JsonSerializer.Serialize(
                new
                {
                    query = parse.GetValue(text),
                    from = from is { } f ? ApiClient.Format(f) : null,
                    to = to is { } t ? ApiClient.Format(t) : null,
                    limit = parse.GetValue(limit),
                    signals = CliContext.ParseSignals(parse.GetValue(signals)),
                },
                CliApp.Web);
            using var api = context.Api();
            var result = (await api.SendJsonAsync(HttpMethod.Post, "api/query", body, cancellationToken))!.Value;
            var format = parse.GetValue(output);
            if (format == "json")
            {
                await CliApp.WriteJsonAsync(host, result);
                return ExitCodes.Ok;
            }

            var headers = result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString() ?? "").ToList();
            var rows = result.GetProperty("rows").EnumerateArray().Select(r => r.EnumerateArray().Select(Cell).ToList()).ToList();
            if (format == "csv")
            {
                Csv.WriteRow(host.Out, headers);
                foreach (var row in rows)
                {
                    Csv.WriteRow(host.Out, row);
                }
            }
            else
            {
                Table.Write(host.Out, headers, rows);
            }

            if (result.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True)
            {
                await host.Error.WriteLineAsync($"Only the first {rows.Count} rows are shown: more matched. Narrow the query or raise --limit.");
            }

            return ExitCodes.Ok;
        });
    }

    private static string Cell(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.GetRawText(),
    };

    /// <summary>An optional TQL filter; an unknown option (<c>--nope</c>) is an error rather than taken for the filter.</summary>
    private static Argument<string?> FilterArgument(string description)
    {
        var filter = new Argument<string?>("filter") { Description = description, Arity = ArgumentArity.ZeroOrOne };
        filter.Validators.Add(result =>
        {
            if (result.Tokens is [{ Value: ['-', '-', ..] option }])
            {
                result.AddError($"Unrecognized option '{option}'.");
            }
        });
        return filter;
    }

    private static Option<string?> SignalsOption() => new("--signals") { Description = "Narrow by saved signals: their ids, such as 1,4" };

    private static Option<string?> ColumnsOption() => new("--columns")
    {
        Description = "CSV columns after timestamp, level and message: properties or @Service, @Environment, @Exception, @TraceId, @Resource.<name>..., comma-separated",
    };

    private static IReadOnlyList<string> ParseColumns(string? text) =>
        text is null ? [] : text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
