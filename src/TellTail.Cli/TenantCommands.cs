using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using TellTail.Shipping;

namespace TellTail.Cli;

/// <summary>
/// <c>tenants</c>: list, get, create, rename, disable, enable and delete the tenants of a server that hosts several, as a
/// super-admin: <c>--server</c> is its console (<c>https://admin.&lt;base domain&gt;</c>) and the token one made there.
/// </summary>
public static class TenantCommands
{
    /// <summary>What super-admins' access tokens start with.</summary>
    public const string TokenPrefix = "tts_";

    /// <summary>Where the first Admin's password comes from when no <c>--password-file</c> is given (never a command-line argument).</summary>
    public const string PasswordVariable = "TELLTAIL_ADMIN_PASSWORD";

    private const string TenantsPath = "api/tenants";

    public static bool IsSuperAdminToken(string? token) => token?.StartsWith(TokenPrefix, StringComparison.Ordinal) == true;

    /// <summary>Whether <paramref name="state"/> (<c>GET /api/auth/state</c>) is a console's, and who is signed in there.</summary>
    public static bool IsConsole(JsonElement state, out string? superAdmin)
    {
        superAdmin = null;
        if (!state.TryGetProperty("console", out var console) || console.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        superAdmin = console.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? user.GetProperty("userName").GetString() : null;
        return true;
    }

    public static Command Tenants(CliHost host, GlobalOptions global) =>
        new(
            "tenants",
            "The tenants of a server that hosts several (super-admins): list, get, create, rename, disable, enable, delete. " +
            "--server is the console, https://admin.<base domain>, and --token an access token created there (tts_...).")
        {
            List(host, global),
            Get(host, global),
            Create(host, global),
            Rename(host, global),
            Switch(host, global, "disable", "Stop serving a tenant; its data stays."),
            Switch(host, global, "enable", "Serve a disabled tenant again."),
            Delete(host, global),
        };

    private static Command List(CliHost host, GlobalOptions global)
    {
        var output = CliApp.OutputOption("table", "json");
        return new Command("list", "List tenants with how much they hold.") { output }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var tenants = (await api.GetJsonAsync(TenantsPath, cancellationToken)).GetProperty("tenants");
            if (parse.GetValue(output) == "json")
            {
                await CliApp.WriteJsonAsync(host, tenants);
            }
            else
            {
                Table.Write(
                    host.Out,
                    ["NAME", "TITLE", "STATUS", "USERS", "EVENTS", "BYTES", "EVENTS/MIN", "LAST EVENT"],
                    tenants.EnumerateArray().Select(t =>
                    {
                        var overview = t.GetProperty("overview");
                        return new[]
                        {
                            Text(t, "slug"), Text(t, "name"), Status(t), Text(overview, "users"), Text(overview, "events"), Text(overview, "storageBytes"),
                            overview.ValueKind == JsonValueKind.Object ? overview.GetProperty("eventsPerMinute").GetDouble().ToString("0.#", CultureInfo.InvariantCulture) : "",
                            Text(overview, "lastEventAt"),
                        };
                    }));
            }

            return ExitCodes.Ok;
        });
    }

    private static Command Get(CliHost host, GlobalOptions global)
    {
        var name = NameArgument();
        return new Command("get", "Show a tenant as JSON.") { name }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            await CliApp.WriteJsonAsync(host, await api.GetJsonAsync(PathOf(parse.GetValue(name)!), cancellationToken));
            return ExitCodes.Ok;
        });
    }

    private static Command Create(CliHost host, GlobalOptions global)
    {
        var name = NameArgument();
        var title = new Option<string?>("--title") { Description = "What it is shown as (default: its name)" };
        var admin = new Option<string>("--admin") { Description = "The user name of its first Admin", Required = true };
        var passwordFile = new Option<string?>("--password-file") { Description = $"A file whose first line is that Admin's password (- for standard input); else {PasswordVariable}, else a prompt" };
        return new Command("create", "Create a tenant with its first Admin, and serve it; prints it as JSON.") { name, title, admin, passwordFile }.WithAction(async (parse, cancellationToken) =>
        {
            var context = CliContext.Resolve(host, global, parse);
            var password = await PasswordAsync(host, parse.GetValue(passwordFile), cancellationToken);
            var body = JsonSerializer.Serialize(
                new { slug = parse.GetValue(name), name = parse.GetValue(title), admin = new { userName = parse.GetValue(admin), password } }, CliApp.Web);
            using var api = context.Api();
            var created = (await api.SendJsonAsync(HttpMethod.Post, TenantsPath, body, cancellationToken))!.Value;
            await CliApp.WriteJsonAsync(host, created);
            await host.Error.WriteLineAsync(TerminalText.Escape($"Created {Text(created, "slug")}: {Text(created, "url")}"));
            return ExitCodes.Ok;
        });
    }

    private static Command Rename(CliHost host, GlobalOptions global)
    {
        var name = NameArgument();
        var title = new Argument<string>("title") { Description = "What it is shown as from now on" };
        return new Command("rename", "Change what a tenant is shown as; its name in the address stays.") { name, title }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var body = JsonSerializer.Serialize(new { name = parse.GetValue(title) }, CliApp.Web);
            await api.SendJsonAsync(HttpMethod.Put, PathOf(parse.GetValue(name)!), body, cancellationToken);
            await host.Error.WriteLineAsync(TerminalText.Escape($"Renamed {parse.GetValue(name)}."));
            return ExitCodes.Ok;
        });
    }

    private static Command Switch(CliHost host, GlobalOptions global, string verb, string description)
    {
        var name = NameArgument();
        return new Command(verb, description) { name }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var tenant = (await api.SendJsonAsync(HttpMethod.Post, $"{PathOf(parse.GetValue(name)!)}/{verb}", null, cancellationToken))!.Value;
            await host.Error.WriteLineAsync(TerminalText.Escape($"{Text(tenant, "slug")}: {Status(tenant)}{(Text(tenant, "error") is { Length: > 0 } error ? $". {error}" : "")}"));

            // Enabled, but it couldn't start: the server goes on trying.
            return Text(tenant, "status") == "failed" ? ExitCodes.Error : ExitCodes.Ok;
        });
    }

    private static Command Delete(CliHost host, GlobalOptions global)
    {
        var name = NameArgument();
        var yes = new Option<bool>("--yes", "-y") { Description = "Don't ask before deleting the tenant's data" };
        return new Command("delete", "Delete a disabled tenant with all its data. There is no undo.") { name, yes }.WithAction(async (parse, cancellationToken) =>
        {
            var context = CliContext.Resolve(host, global, parse);
            var slug = parse.GetValue(name)!;
            if (!parse.GetValue(yes))
            {
                if (host.IsInputRedirected())
                {
                    throw CliException.Usage("Deleting a tenant removes all its data: pass --yes to confirm.");
                }

                if (host.Prompt($"This removes all events, users and settings of {slug} on {context.Server}. Type its name to continue: ")?.Trim() != slug)
                {
                    throw CliException.Usage("Not deleted.");
                }
            }

            using var api = context.Api();
            await api.SendJsonAsync(HttpMethod.Delete, ApiClient.WithQuery(PathOf(slug), ("confirm", slug)), null, cancellationToken);
            await host.Error.WriteLineAsync(TerminalText.Escape($"Deleted {slug}."));
            return ExitCodes.Ok;
        });
    }

    private static Argument<string> NameArgument() => new("name") { Description = "The tenant's name in its address: acme in acme.logs.example.com" };

    private static string PathOf(string slug) => $"{TenantsPath}/{Uri.EscapeDataString(slug)}";

    // Active, but not running: what it does instead says more.
    private static string Status(JsonElement tenant) => Text(tenant, "state") == "active" ? Text(tenant, "status") : Text(tenant, "state");

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Null => "",
            _ => value.GetRawText(),
        } : "";

    private static async Task<string> PasswordAsync(CliHost host, string? file, CancellationToken cancellationToken)
    {
        string? password;
        if (file is not null)
        {
            password = SecretFile.FirstLine(await CliApp.ReadInputAsync(host, file, cancellationToken));
        }
        else if (host.GetEnvironmentVariable(PasswordVariable) is { Length: > 0 } fromEnvironment)
        {
            password = fromEnvironment;
        }
        else
        {
            password = host.PromptSecret("Password for the tenant's first Admin: ");
            if (password is { Length: > 0 } && host.PromptSecret("Repeat the password: ") != password)
            {
                throw CliException.Usage("The passwords don't match.");
            }
        }

        return string.IsNullOrEmpty(password)
            ? throw CliException.Usage($"No password: use --password-file or {PasswordVariable}, or type it when asked.")
            : password;
    }
}
