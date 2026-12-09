using System.CommandLine;
using System.Globalization;
using System.Text.Json;

namespace TellTail.Cli;

/// <summary><c>admin snapshot create|status</c>: snapshots of the server's event data (Admin; embedded store).</summary>
public static class SnapshotCommands
{
    private const string SnapshotPath = "api/admin/snapshots";

    /// <summary>How often <c>create --wait</c> asks whether the snapshot is done (tests shorten it).</summary>
    internal static TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    public static Command Snapshot(CliHost host, GlobalOptions global) => new(
        "snapshot",
        "Snapshots of the server's event data (events, spans, metrics, profiles) to the folder or bucket the server is configured with " +
        "(Snapshots:Destination). Restore one with the server's own `snapshot restore` command, with the server stopped.")
    {
        Create(host, global),
        Status(host, global),
    };

    private static Command Create(CliHost host, GlobalOptions global)
    {
        var wait = new Option<bool>("--wait") { Description = "Wait for the snapshot to finish, and fail if it does" };
        var command = new Command("create", "Take a snapshot now, in the background on the server (only what changed since the last one is copied).") { wait };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var started = await api.SendJsonAsync(HttpMethod.Post, SnapshotPath, null, cancellationToken);
            var destination = started?.GetProperty("destination").GetString();
            var id = started?.GetProperty("id").GetString();
            await host.Error.WriteLineAsync($"Taking snapshot {TerminalText.Escape(id)} to {TerminalText.Escape(destination)}.");
            if (!parse.GetValue(wait))
            {
                return ExitCodes.Ok;
            }

            // Follows the run it started: while the server says it is taking it, then its result (the embedded store
            // runs on one server, so the status comes from the one taking it).
            while (true)
            {
                await Task.Delay(PollInterval, cancellationToken);
                var status = await api.GetJsonAsync(SnapshotPath, cancellationToken);
                if (status.TryGetProperty("currentId", out var current) && current.ValueKind == JsonValueKind.String && current.GetString() == id)
                {
                    continue;
                }

                // Its run, among the server's recent ones (another may have ended since).
                if (FindRun(status, id) is not { } last)
                {
                    throw new CliException(ExitCodes.Error, $"The server no longer knows snapshot {TerminalText.Escape(id)} (did it restart?); see its log.");
                }

                if (!last.GetProperty("succeeded").GetBoolean())
                {
                    throw new CliException(ExitCodes.Error, $"The snapshot failed: {TerminalText.Escape(last.GetProperty("error").GetString())}");
                }

                await host.Out.WriteLineAsync(
                    $"Took snapshot {last.GetProperty("id").GetString()}: {Number(last.GetProperty("files").GetInt32())} files, " +
                    $"{Number(last.GetProperty("copiedFiles").GetInt32())} copied ({Number(last.GetProperty("copiedBytes").GetInt64())} bytes); " +
                    $"deleted {Number(last.GetProperty("snapshotsDeleted").GetInt32())} older snapshots.");
                if (last.TryGetProperty("warning", out var warning) && warning.ValueKind == JsonValueKind.String)
                {
                    await host.Error.WriteLineAsync(TerminalText.Escape(warning.GetString()));
                }

                return ExitCodes.Ok;
            }
        });
    }

    private static Command Status(CliHost host, GlobalOptions global)
    {
        var output = CliApp.OutputOption("text", "json");
        return new Command("status", "Show the snapshot settings, the last run and the snapshots in the destination.") { output }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var status = await api.GetJsonAsync(SnapshotPath, cancellationToken);
            if (parse.GetValue(output) == "json")
            {
                await CliApp.WriteJsonAsync(host, status);
                return ExitCodes.Ok;
            }

            if (!status.GetProperty("supported").GetBoolean())
            {
                await host.Out.WriteLineAsync("Snapshots are for the embedded store; this server runs on ClickHouse (use ClickHouse's own backups).");
                return ExitCodes.Ok;
            }

            if (!status.GetProperty("configured").GetBoolean())
            {
                await host.Out.WriteLineAsync(
                    "Snapshots: no destination is set. Set Snapshots:Destination in the server's configuration (a folder, best on another volume "
                    + "than the data folder, or s3://bucket/prefix) and restart it.");
                return ExitCodes.Ok;
            }

            var schedule = status.GetProperty("schedule");
            var destination = TerminalText.Escape(status.GetProperty("destination").GetString());
            await host.Out.WriteLineAsync(schedule.GetProperty("enabled").GetBoolean()
                ? $"Scheduled snapshots: every {TimeSpan.FromSeconds(schedule.GetProperty("intervalSeconds").GetInt32()).ToString("c", CultureInfo.InvariantCulture)}, " +
                  $"keeping {Number(schedule.GetProperty("retain").GetInt32())}, to {destination}"
                : $"Scheduled snapshots: off (Snapshots:Enabled); taken on request to {destination}");
            if (status.GetProperty("running").GetBoolean())
            {
                await host.Out.WriteLineAsync("A snapshot is being taken now.");
            }

            if (status.TryGetProperty("lastRun", out var last) && last.ValueKind == JsonValueKind.Object)
            {
                var at = ApiClient.Format(last.GetProperty("at").GetDateTimeOffset());
                await host.Out.WriteLineAsync(last.GetProperty("succeeded").GetBoolean()
                    ? $"Last run: {at}, took {last.GetProperty("id").GetString()}"
                    : $"Last run: {at}, FAILED: {TerminalText.Escape(last.GetProperty("error").GetString())}");
            }

            if (status.TryGetProperty("nextRunAt", out var next) && next.ValueKind == JsonValueKind.String)
            {
                await host.Out.WriteLineAsync($"Next run: {ApiClient.Format(next.GetDateTimeOffset())}");
            }

            if (status.TryGetProperty("snapshotsError", out var error) && error.ValueKind == JsonValueKind.String)
            {
                await host.Out.WriteLineAsync($"Can't list the destination: {TerminalText.Escape(error.GetString())}");
            }

            var snapshots = status.GetProperty("snapshots").EnumerateArray().ToList();
            if (snapshots.Count > 0)
            {
                await host.Out.WriteLineAsync();
                Table.Write(host.Out, ["ID", "TAKEN", "KIND", "SEGMENTS", "FILES", "BYTES", "COPIED BYTES"], snapshots.Select(s => (IReadOnlyList<string>)
                [
                    s.GetProperty("id").GetString()!,
                    ApiClient.Format(s.GetProperty("createdAt").GetDateTimeOffset()),
                    (s.GetProperty("scheduled").GetBoolean() ? "scheduled" : "on request") + (s.GetProperty("own").GetBoolean() ? "" : ", other store"),
                    Number(s.GetProperty("segments").GetInt64()),
                    Number(s.GetProperty("files").GetInt32()),
                    Number(s.GetProperty("bytes").GetInt64()),
                    Number(s.GetProperty("copiedBytes").GetInt64()),
                ]));
            }

            return ExitCodes.Ok;
        });
    }

    private static string Number(long n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>The run of snapshot <paramref name="id"/> in the status: its last run, or one of its recent runs.</summary>
    private static JsonElement? FindRun(JsonElement status, string? id)
    {
        if (status.TryGetProperty("lastRun", out var last) && last.ValueKind == JsonValueKind.Object && last.GetProperty("id").GetString() == id)
        {
            return last;
        }

        if (status.TryGetProperty("recentRuns", out var recent) && recent.ValueKind == JsonValueKind.Array)
        {
            foreach (var run in recent.EnumerateArray())
            {
                if (run.ValueKind == JsonValueKind.Object && run.GetProperty("id").GetString() == id)
                {
                    return run;
                }
            }
        }

        return null;
    }
}
