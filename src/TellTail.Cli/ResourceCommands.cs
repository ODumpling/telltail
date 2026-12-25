using System.CommandLine;
using System.Globalization;
using System.Text.Json;

namespace TellTail.Cli;

/// <summary>
/// <c>signals</c>, <c>dashboards</c>, <c>alerts</c>, <c>reports</c>, <c>rollups</c> and <c>apikeys</c>: list, get, create, update and delete through the
/// API. Bodies are the API's own JSON, passed through: <c>get</c> prints what <c>update -f</c> takes back.
/// </summary>
public static class ResourceCommands
{
    public static Command Signals(CliHost host, GlobalOptions global) => Crud(
        host, global, "signals", "signal", "api/signals", "Saved filters (signals): list, get, create, update, delete.",
        ["ID", "TITLE", "GROUP", "FILTER"],
        s => [Id(s), Str(s, "title"), Str(s, "group"), Str(s, "filter")]);

    public static Command Dashboards(CliHost host, GlobalOptions global) => Crud(
        host, global, "dashboards", "dashboard", "api/dashboards", "Dashboards: list, get, create, update, delete.",
        ["ID", "TITLE", "PANELS", "UPDATED"],
        d => [Id(d), Str(d, "title"), d.TryGetProperty("panels", out var panels) && panels.ValueKind == JsonValueKind.Array
            ? panels.GetArrayLength().ToString(CultureInfo.InvariantCulture) : "", Str(d, "updatedAt")]);

    public static Command Alerts(CliHost host, GlobalOptions global)
    {
        var command = Crud(
            host, global, "alerts", "alert", "api/alerts", "Alert rules: list, get, create, update, delete, mute, unmute.",
            ["ID", "TITLE", "STATUS", "MUTED", "QUERY"],
            a => [Id(a), Str(a, "title"), a.TryGetProperty("state", out var state) ? Str(state, "status") : "",
                a.TryGetProperty("muted", out var muted) && muted.ValueKind == JsonValueKind.True ? "yes" : "no", Str(a, "query")]);
        command.Subcommands.Add(Mute(host, global, muted: true));
        command.Subcommands.Add(Mute(host, global, muted: false));
        return command;
    }

    public static Command Rollups(CliHost host, GlobalOptions global)
    {
        var command = Crud(
            host, global, "rollups", "rollup", "api/rollups", "Rollups (buckets long-range queries read): list, get, create, update, delete, rebuild.",
            ["ID", "NAME", "INTERVAL", "STATUS", "BUILT TO", "MANAGED", "QUERY"],
            r => [Id(r), Str(r, "name"), Str(r, "interval"), Str(r, "status"), Str(r, "builtTo"),
                r.TryGetProperty("managed", out var managed) && managed.ValueKind == JsonValueKind.True ? "templates" : "", Str(r, "query")]);
        var id = IdArgument("The rollup's id");
        command.Subcommands.Add(new Command("rebuild", "Build a rollup's buckets again from the events stored now.") { id }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            await api.SendJsonAsync(HttpMethod.Post, $"api/rollups/{Format(parse.GetValue(id))}/rebuild", null, cancellationToken);
            await host.Error.WriteLineAsync($"Rebuilding rollup {Format(parse.GetValue(id))}: queries read the events until it is built.");
            return ExitCodes.Ok;
        }));
        return command;
    }

    public static Command ApiKeys(CliHost host, GlobalOptions global)
    {
        string[] headers = ["ID", "TITLE", "PREFIX", "PERMISSIONS", "MINIMUM LEVEL", "REVOKED"];
        static IReadOnlyList<string> Row(JsonElement k) =>
        [
            Id(k), Str(k, "title"), Str(k, "tokenPrefix"),
            k.TryGetProperty("permissions", out var p) && p.ValueKind == JsonValueKind.Array ? string.Join(",", p.EnumerateArray().Select(x => x.GetString())) : "",
            Str(k, "minimumLevel"), Str(k, "revokedAt"),
        ];

        var list = List(host, global, "api/apikeys", "List API keys (never their tokens).", headers, Row);

        var getId = IdArgument("The key's id");
        var get = new Command("get", "Show an API key as JSON.") { getId }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var id = parse.GetValue(getId);
            var keys = await api.GetJsonAsync("api/apikeys", cancellationToken);
            var key = keys.EnumerateArray().FirstOrDefault(k => k.GetProperty("id").GetInt32() == id);
            if (key.ValueKind != JsonValueKind.Object)
            {
                throw new CliException(ExitCodes.NotFound, $"No API key {id}.");
            }

            await CliApp.WriteJsonAsync(host, key);
            return ExitCodes.Ok;
        });

        var file = FileOption("The key as JSON: {\"title\", \"permissions\": [\"ingest\", \"read\"], \"minimumLevel\", \"appliedProperties\", \"public\", \"allowedOrigins\", \"requestsPerMinute\", \"clientRequestsPerMinute\"}");
        var title = new Option<string?>("--title") { Description = "The key's title" };
        var permissions = new Option<string[]>("--permission") { Description = "ingest or read (repeatable; default ingest)" };
        permissions.AcceptOnlyFromAmong("ingest", "read");
        var minimumLevel = new Option<string?>("--minimum-level") { Description = "Drop events below this level" };
        var applied = new Option<string[]>("--property") { Description = "A property added to every event sent with the key: name=value (repeatable)" };
        var origins = new Option<string[]>("--origin") { Description = "Make a public (browser) key, ingest only, usable from this origin: https://app.example.com or https://*.example.com (repeatable)" };
        var requestsPerMinute = new Option<int?>("--requests-per-minute") { Description = "A public key's limit from all clients together (default: the server's Ingest:Browser:RequestsPerMinute)" };
        var clientRequestsPerMinute = new Option<int?>("--client-requests-per-minute") { Description = "A public key's limit from one client address (default: the server's Ingest:Browser:ClientRequestsPerMinute)" };
        var create = new Command(
            "create",
            "Create an API key, from -f or from options. Prints the key with its token: the only time the token is shown.")
        {
            file, title, permissions, minimumLevel, applied, origins, requestsPerMinute, clientRequestsPerMinute,
        };
        create.WithAction(async (parse, cancellationToken) =>
        {
            string body;
            if (parse.GetValue(file) is { } path)
            {
                if (parse.GetValue(title) is not null || parse.GetValue(permissions) is { Length: > 0 } || parse.GetValue(minimumLevel) is not null
                    || parse.GetValue(applied) is { Length: > 0 } || parse.GetValue(origins) is { Length: > 0 }
                    || parse.GetValue(requestsPerMinute) is not null || parse.GetValue(clientRequestsPerMinute) is not null)
                {
                    throw CliException.Usage("Use -f or the key's options, not both.");
                }

                body = CliApp.RequireJson(await CliApp.ReadInputAsync(host, path, cancellationToken), path == "-" ? "Standard input" : path);
            }
            else
            {
                if (parse.GetValue(title) is not { Length: > 0 } keyTitle)
                {
                    throw CliException.Usage("Give the key a --title (or its JSON with -f).");
                }

                if (parse.GetValue(origins) is not { Length: > 0 } && (parse.GetValue(requestsPerMinute) is not null || parse.GetValue(clientRequestsPerMinute) is not null))
                {
                    throw CliException.Usage("Rate limits are for public keys: give the key's --origin too.");
                }

                body = JsonSerializer.Serialize(
                    new
                    {
                        title = keyTitle,
                        permissions = parse.GetValue(permissions) is { Length: > 0 } given ? given : null,
                        minimumLevel = parse.GetValue(minimumLevel),
                        appliedProperties = IngestCommand.ParseProperties(parse.GetValue(applied) ?? []).ToDictionary(p => p.Key, p => p.Value.GetString()),
                        @public = parse.GetValue(origins) is { Length: > 0 } ? true : (bool?)null,
                        allowedOrigins = parse.GetValue(origins) is { Length: > 0 } allowed ? allowed : null,
                        requestsPerMinute = parse.GetValue(requestsPerMinute),
                        clientRequestsPerMinute = parse.GetValue(clientRequestsPerMinute),
                    },
                    CliApp.Web);
            }

            using var api = CliContext.Resolve(host, global, parse).Api();
            var created = (await api.SendJsonAsync(HttpMethod.Post, "api/apikeys", body, cancellationToken))!.Value;
            await CliApp.WriteJsonAsync(host, created);
            await host.Error.WriteLineAsync("Copy the token now: it isn't shown again.");
            return ExitCodes.Ok;
        });

        var revokeId = IdArgument("The key's id");
        var delete = new Command("delete", "Revoke an API key: events sent with it are refused from now on.") { revokeId };
        delete.Aliases.Add("revoke");
        delete.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var id = parse.GetValue(revokeId);
            await api.SendJsonAsync(HttpMethod.Delete, $"api/apikeys/{id.ToString(CultureInfo.InvariantCulture)}", null, cancellationToken);
            await host.Error.WriteLineAsync($"Revoked API key {id.ToString(CultureInfo.InvariantCulture)}.");
            return ExitCodes.Ok;
        });

        return new Command("apikeys", "API keys (Admin): list, get, create, delete (revoke).") { list, get, create, delete };
    }

    public static Command Reports(CliHost host, GlobalOptions global)
    {
        var command = Crud(
            host, global, "reports", "report", "api/reports", "Scheduled reports: list, get, create, update, delete, send.",
            ["ID", "TITLE", "SENDS", "SCHEDULE", "ENABLED", "LAST RUN"],
            r =>
            [
                Id(r), Str(r, "title"),
                Str(r, "kind") == "dashboard" ? $"{Str(r, "dashboardTitle")} ({Str(r, "format")})" : $"query ({Str(r, "format")})",
                Str(r, "schedule"),
                r.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True ? "yes" : "no",
                Str(r, "lastStatus") is { Length: > 0 } status ? $"{status} {Str(r, "lastRunAt")}" : "",
            ]);
        command.Subcommands.Add(SendReport(host, global));
        return command;
    }

    private static Command Crud(
        CliHost host, GlobalOptions global, string name, string noun, string path, string description,
        IReadOnlyList<string> headers, Func<JsonElement, IReadOnlyList<string>> row)
    {
        var list = List(host, global, path, $"List {name}.", headers, row);

        var getId = IdArgument($"The {noun}'s id");
        var get = new Command("get", $"Show a {noun} as JSON (what update -f takes).") { getId }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            await CliApp.WriteJsonAsync(host, await api.GetJsonAsync($"{path}/{Format(parse.GetValue(getId))}", cancellationToken));
            return ExitCodes.Ok;
        });

        var createFile = FileOption($"The {noun} as JSON (a file, or - for standard input)");
        createFile.Required = true;
        var create = new Command("create", $"Create a {noun} from JSON; prints it as saved.") { createFile }.WithAction(async (parse, cancellationToken) =>
        {
            var body = await ReadBodyAsync(host, parse.GetValue(createFile)!, cancellationToken);
            using var api = CliContext.Resolve(host, global, parse).Api();
            await CliApp.WriteJsonAsync(host, (await api.SendJsonAsync(HttpMethod.Post, path, body, cancellationToken))!.Value);
            return ExitCodes.Ok;
        });

        var updateId = IdArgument($"The {noun}'s id");
        var updateFile = FileOption($"The {noun} as JSON, whole (a file, or - for standard input)");
        updateFile.Required = true;
        var update = new Command("update", $"Replace a {noun} with JSON (start from get); prints it as saved.") { updateId, updateFile }.WithAction(async (parse, cancellationToken) =>
        {
            var body = await ReadBodyAsync(host, parse.GetValue(updateFile)!, cancellationToken);
            using var api = CliContext.Resolve(host, global, parse).Api();
            await CliApp.WriteJsonAsync(host, (await api.SendJsonAsync(HttpMethod.Put, $"{path}/{Format(parse.GetValue(updateId))}", body, cancellationToken))!.Value);
            return ExitCodes.Ok;
        });

        var deleteId = IdArgument($"The {noun}'s id");
        var delete = new Command("delete", $"Delete a {noun}.") { deleteId }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var id = Format(parse.GetValue(deleteId));
            await api.SendJsonAsync(HttpMethod.Delete, $"{path}/{id}", null, cancellationToken);
            await host.Error.WriteLineAsync($"Deleted {noun} {id}.");
            return ExitCodes.Ok;
        });

        return new Command(name, description) { list, get, create, update, delete };
    }

    private static Command List(
        CliHost host, GlobalOptions global, string path, string description, IReadOnlyList<string> headers, Func<JsonElement, IReadOnlyList<string>> row)
    {
        var output = CliApp.OutputOption("table", "json");
        return new Command("list", description) { output }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var items = await api.GetJsonAsync(path, cancellationToken);
            if (parse.GetValue(output) == "json")
            {
                await CliApp.WriteJsonAsync(host, items);
            }
            else
            {
                Table.Write(host.Out, headers, items.EnumerateArray().Select(row));
            }

            return ExitCodes.Ok;
        });
    }

    private static Command Mute(CliHost host, GlobalOptions global, bool muted)
    {
        var id = IdArgument("The alert's id");
        var command = new Command(muted ? "mute" : "unmute", muted ? "Mute an alert: it is still evaluated, but notifies no one." : "Unmute an alert.") { id };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var body = JsonSerializer.Serialize(new { muted }, CliApp.Web);
            await api.SendJsonAsync(HttpMethod.Put, $"api/alerts/{Format(parse.GetValue(id))}/muted", body, cancellationToken);
            await host.Error.WriteLineAsync($"{(muted ? "Muted" : "Unmuted")} alert {Format(parse.GetValue(id))}.");
            return ExitCodes.Ok;
        });
    }

    /// <summary><c>reports send</c>: makes and sends the report now; exits 1 unless every destination got it.</summary>
    private static Command SendReport(CliHost host, GlobalOptions global)
    {
        var id = IdArgument("The report's id");
        var command = new Command("send", "Make and send a report now (it is saved as its latest run); prints how it went.") { id };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var result = (await api.SendJsonAsync(HttpMethod.Post, $"api/reports/{Format(parse.GetValue(id))}/send", null, cancellationToken))!.Value;
            await CliApp.WriteJsonAsync(host, result);
            return Str(result, "status") == "sent" ? ExitCodes.Ok : ExitCodes.Error;
        });
    }

    private static async Task<string> ReadBodyAsync(CliHost host, string path, CancellationToken cancellationToken) =>
        CliApp.RequireJson(await CliApp.ReadInputAsync(host, path, cancellationToken), path == "-" ? "Standard input" : path);

    private static Argument<int> IdArgument(string description) => new("id") { Description = description };

    private static Option<string?> FileOption(string description) => new("--file", "-f") { Description = description };

    private static string Format(int id) => id.ToString(CultureInfo.InvariantCulture);

    private static string Id(JsonElement item) => item.TryGetProperty("id", out var id) ? id.GetRawText() : "";

    private static string Str(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Null => "",
            _ => value.GetRawText(),
        } : "";
}
