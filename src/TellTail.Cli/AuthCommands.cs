using System.CommandLine;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace TellTail.Cli;

/// <summary><c>login</c>, <c>logout</c>, <c>whoami</c> and <c>profiles</c>.</summary>
public static class AuthCommands
{
    /// <summary>What access tokens start with (API keys start with <c>tt_</c>).</summary>
    public const string AccessTokenPrefix = "ttu_";

    public static bool IsAccessToken(string? token) => token?.StartsWith(AccessTokenPrefix, StringComparison.Ordinal) == true;

    public static Command Login(CliHost host, GlobalOptions global)
    {
        var user = new Option<string?>("--user", "-u") { Description = "User name to sign in with (prompted when neither it nor --token is given)" };
        var days = new Option<int>("--expires-in-days")
        {
            Description = "Lifetime of the access token login creates, 1-365 days",
            DefaultValueFactory = _ => 90,
        };
        var command = new Command(
            "login",
            "Sign in and save the server and an access token as a profile. With --token, saves that token (or API key; '-' reads it " +
            "from standard input); otherwise asks for a user name and password and creates an access token for this machine.")
        {
            user,
            days,
        };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var context = CliContext.Resolve(host, global, parse);
            var server = context.Server;
            var userName = parse.GetValue(user);
            var token = parse.GetValue(global.Token);
            if (userName is not null)
            {
                if (token is not null)
                {
                    throw CliException.Usage("Use --user (password sign-in) or --token, not both.");
                }

                // An explicit user signs in with the password, whatever the environment holds.
                if (host.GetEnvironmentVariable("TELLTAIL_TOKEN") is { Length: > 0 })
                {
                    await host.Error.WriteLineAsync("Note: TELLTAIL_TOKEN is ignored: --user signs in with a password.");
                }
            }
            else
            {
                token ??= host.GetEnvironmentVariable("TELLTAIL_TOKEN");
            }

            if (token == "-")
            {
                // Never on the command line (shell history): asked for without echo on a terminal, else read from standard input.
                if (host.IsInputRedirected())
                {
                    using var reader = new StreamReader(host.OpenStandardInput());
                    token = (await reader.ReadLineAsync(cancellationToken))?.Trim();
                }
                else
                {
                    token = host.PromptSecret("Access token: ")?.Trim();
                }

                if (string.IsNullOrEmpty(token))
                {
                    throw CliException.Usage("--token -: no token given.");
                }
            }

            using var anonymous = new ApiClient(host, server, null);
            var state = await anonymous.GetJsonAsync("api/auth/state", cancellationToken);
            var enabled = state.TryGetProperty("enabled", out var on) && on.ValueKind == JsonValueKind.True;
            void Save(string? saved)
            {
                var config = context.Config;
                config.Profiles[context.ProfileName] = new CliProfile { Server = server.AbsoluteUri, Token = string.IsNullOrEmpty(saved) ? null : saved };
                config.CurrentProfile = context.ProfileName;
                config.Save(host.ConfigPath);
            }

            if (string.IsNullOrEmpty(token) && TenantCommands.IsConsole(state, out _))
            {
                throw CliException.Usage(
                    $"{server} is a console for super-admins: create an access token there (Access tokens), then run `telltail login --server {server} --token -`.");
            }

            string summary;
            if (!string.IsNullOrEmpty(token))
            {
                summary = await VerifyAsync(host, server, token, cancellationToken);
                Save(token);
            }
            else if (!enabled)
            {
                summary = "Sign-in is off on this server, so no token is needed";
                Save(null);
            }
            else
            {
                userName ??= host.Prompt("User name (leave empty to paste an access token): ")?.Trim();
                if (string.IsNullOrEmpty(userName))
                {
                    token = host.PromptSecret("Access token: ")?.Trim();
                    if (string.IsNullOrEmpty(token))
                    {
                        throw CliException.Usage("No user name or token given.");
                    }

                    summary = await VerifyAsync(host, server, token, cancellationToken);
                    Save(token);
                }
                else
                {
                    var password = host.PromptSecret("Password: ") ?? "";
                    var expires = parse.GetValue(days);
                    if (expires is < 1 or > 365)
                    {
                        throw CliException.Usage("--expires-in-days: use 1-365.");
                    }

                    summary = await SignInAsync(host, server, userName, password, expires, Save, cancellationToken);
                }
            }

            await host.Error.WriteLineAsync(TerminalText.Escape($"{summary}. Saved as profile '{context.ProfileName}' in {host.ConfigPath}."));
            return ExitCodes.Ok;
        });
    }

    /// <summary>Checks a token or key against the server; returns what it is, or throws when it isn't accepted.</summary>
    private static async Task<string> VerifyAsync(CliHost host, Uri server, string token, CancellationToken cancellationToken)
    {
        using var api = new ApiClient(host, server, token);
        if (TenantCommands.IsSuperAdminToken(token))
        {
            return TenantCommands.IsConsole(await api.GetJsonAsync("api/auth/state", cancellationToken), out var superAdmin)
                ? superAdmin is null
                    ? throw new CliException(ExitCodes.Auth, "The server didn't accept the token: it is invalid, expired or revoked.")
                    : $"Signed in to {server} as the super-admin {superAdmin}"
                : throw new CliException(ExitCodes.Auth, $"The token is a super-admin's, and {server} isn't a console: use https://admin.<base domain>.");
        }

        if (IsAccessToken(token))
        {
            var state = await api.GetJsonAsync("api/auth/state", cancellationToken);
            if (state.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
            {
                return "Sign-in is off on this server, so the token isn't needed";
            }

            if (!state.TryGetProperty("user", out var signedIn) || signedIn.ValueKind != JsonValueKind.Object)
            {
                throw new CliException(ExitCodes.Auth, "The server didn't accept the token: it is invalid, expired or revoked.");
            }

            return $"Signed in to {server} as {Describe(signedIn)}";
        }

        try
        {
            await api.GetJsonAsync("api/events?limit=1", cancellationToken);
            return $"API key accepted by {server} (it can read events)";
        }
        catch (CliException ex) when (ex.ExitCode == ExitCodes.Auth && ex.Message.Contains("isn't allowed", StringComparison.Ordinal))
        {
            await host.Error.WriteLineAsync("Note: this API key can't read events; only `telltail ingest` will work with it.");
            return $"API key saved for {server}";
        }
        catch (CliException ex) when (ex.ExitCode == ExitCodes.Auth)
        {
            throw new CliException(ExitCodes.Auth, "The server didn't accept the API key: it is invalid or revoked.");
        }
    }

    /// <summary>
    /// Signs in with the password (cookie), creates an access token for this machine, has <paramref name="save"/> keep it,
    /// and signs the cookie out. When saving fails the new token is revoked (best effort) before the error is passed on,
    /// so no token is left that nobody has.
    /// </summary>
    private static async Task<string> SignInAsync(
        CliHost host, Uri server, string userName, string password, int expiresInDays, Action<string> save, CancellationToken cancellationToken)
    {
        using var api = new ApiClient(host, server, null);
        using var login = new HttpRequestMessage(HttpMethod.Post, "api/auth/login") { Content = JsonContent.Create(new { userName, password }) };
        HttpResponseMessage response;
        try
        {
            response = await api.SendAsync(login, cancellationToken);
        }
        catch (CliException ex) when (ex.ExitCode == ExitCodes.Auth)
        {
            throw new CliException(
                ExitCodes.Auth,
                "Sign-in failed: wrong user name or password, or the account is locked or disabled.",
                ["If you sign in with single sign-on, create an access token under Settings > Access tokens and run `telltail login --token -`."]);
        }

        JsonElement signedIn;
        using (response)
        {
            api.Cookie = string.Join("; ", response.Headers.TryGetValues("Set-Cookie", out var cookies)
                ? cookies.Select(c => c.Split(';', 2)[0]).Where(c => c.Contains('=', StringComparison.Ordinal))
                : []);
            signedIn = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        }

        try
        {
            var name = $"cli on {host.MachineName}";
            var body = JsonSerializer.Serialize(new { name, expiresInDays }, CliApp.Web);
            var created = (await api.SendJsonAsync(HttpMethod.Post, "api/auth/tokens", body, cancellationToken))!.Value;
            var expires = created.GetProperty("accessToken").GetProperty("expiresAt").GetDateTimeOffset();
            try
            {
                save(created.GetProperty("token").GetString()!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CliException)
            {
                // Still signed in by cookie: revoke the token nobody has.
                var id = created.GetProperty("accessToken").GetProperty("id").GetInt32();
                var revoked = "The new access token was revoked.";
                try
                {
                    await api.SendJsonAsync(HttpMethod.Delete, $"api/auth/tokens/{id.ToString(CultureInfo.InvariantCulture)}", null, CancellationToken.None);
                }
                catch (CliException)
                {
                    revoked = $"Revoking the new access token failed: revoke '{name}' under Settings > Access tokens.";
                }

                throw new CliException(ExitCodes.Error, $"Can't save the profile to {host.ConfigPath}: {ex.Message} {revoked}");
            }

            return $"Signed in to {server} as {Describe(signedIn)} with a new access token '{name}' (expires {expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})";
        }
        finally
        {
            try
            {
                using var logout = new HttpRequestMessage(HttpMethod.Post, "api/auth/logout");
                (await api.SendAsync(logout, CancellationToken.None)).Dispose();
            }
            catch (CliException)
            {
                // The cookie session expires on its own.
            }
        }
    }

    private static string Describe(JsonElement user) =>
        $"{user.GetProperty("userName").GetString()}{(user.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String ? $" ({role.GetString()})" : "")}";

    public static Command Logout(CliHost host, GlobalOptions global)
    {
        var command = new Command("logout", "Revoke the profile's access token on the server and remove the profile.");
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var context = CliContext.Resolve(host, global, parse);
            if (context.Profile is not { } profile)
            {
                await host.Error.WriteLineAsync($"No profile '{context.ProfileName}': nothing to do.");
                return ExitCodes.Ok;
            }

            CliException? failure = null;
            if (profile.Token is { } saved && (IsAccessToken(saved) || TenantCommands.IsSuperAdminToken(saved)) && profile.Server is { } savedServer)
            {
                try
                {
                    using var api = new ApiClient(host, CliContext.ParseServer(savedServer), saved);
                    var prefix = saved[..Math.Min(12, saved.Length)];
                    var path = IsAccessToken(saved) ? "api/auth/tokens" : "api/console/tokens";
                    var tokens = await api.GetJsonAsync(path, cancellationToken);
                    if (tokens.EnumerateArray().FirstOrDefault(t => t.GetProperty("prefix").GetString() == prefix) is { ValueKind: JsonValueKind.Object } own)
                    {
                        await api.SendJsonAsync(HttpMethod.Delete, $"{path}/{own.GetProperty("id").GetInt32()}", null, cancellationToken);
                    }
                }
                catch (CliException ex) when (ex.ExitCode == ExitCodes.Auth)
                {
                    // Already invalid: expired, revoked, or the user is gone.
                }
                catch (CliException ex)
                {
                    failure = ex;
                }
            }

            context.Config.Profiles.Remove(context.ProfileName);
            if (context.Config.CurrentProfile == context.ProfileName)
            {
                context.Config.CurrentProfile = null;
            }

            context.Config.Save(host.ConfigPath);
            if (failure is not null)
            {
                throw new CliException(
                    failure.ExitCode,
                    $"Removed profile '{context.ProfileName}', but couldn't revoke its token: {failure.Message} Revoke it under Settings > Access tokens.");
            }

            await host.Error.WriteLineAsync($"Signed out: removed profile '{context.ProfileName}'.");
            return ExitCodes.Ok;
        });
    }

    public static Command WhoAmI(CliHost host, GlobalOptions global)
    {
        var command = new Command("whoami", "Show the server, its version and who the credential signs in as.");
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var context = CliContext.Resolve(host, global, parse);
            using var api = context.Api();
            var version = await api.GetJsonAsync("api/version", cancellationToken);
            var state = await api.GetJsonAsync("api/auth/state", cancellationToken);
            await host.Out.WriteLineAsync(TerminalText.Escape($"Server:  {context.Server} (TellTail {version.GetProperty("version").GetString()})"));
            var who = state.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False ? "anyone (sign-in is off)"
                : state.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Describe(user)
                : TenantCommands.IsConsole(state, out var superAdmin) && superAdmin is not null ? $"{superAdmin} (super-admin)"
                : context.Token is { Length: > 0 } && !IsAccessToken(context.Token) && !TenantCommands.IsSuperAdminToken(context.Token) ? "an API key"
                : context.Token is { Length: > 0 } ? "nobody: the token is invalid, expired or revoked"
                : "nobody: not signed in";
            await host.Out.WriteLineAsync(TerminalText.Escape($"User:    {who}"));
            await host.Out.WriteLineAsync($"Profile: {(context.Profile is null ? $"{context.ProfileName} (not saved)" : context.ProfileName)}");
            return ExitCodes.Ok;
        });
    }

    public static Command Profiles(CliHost host)
    {
        var list = new Command("list", "List the saved profiles (never their tokens).").WithAction(async (parse, cancellationToken) =>
        {
            var config = CliConfig.Load(host.ConfigPath);
            if (config.Profiles.Count == 0)
            {
                await host.Error.WriteLineAsync("No profiles yet: run `telltail login --server <url>`.");
                return ExitCodes.Ok;
            }

            var rows = config.Profiles.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new[]
            {
                p.Key == (config.CurrentProfile ?? CliConfig.DefaultProfile) ? $"* {p.Key}" : $"  {p.Key}",
                p.Value.Server ?? "",
                IsAccessToken(p.Value.Token) || TenantCommands.IsSuperAdminToken(p.Value.Token) ? "access token" : string.IsNullOrEmpty(p.Value.Token) ? "none" : "API key",
            });
            Table.Write(host.Out, ["  PROFILE", "SERVER", "CREDENTIAL"], rows);
            return ExitCodes.Ok;
        });

        var name = new Argument<string>("name") { Description = "The profile to use from now on" };
        var use = new Command("use", "Make a saved profile the current one.") { name }.WithAction(async (parse, cancellationToken) =>
        {
            var config = CliConfig.Load(host.ConfigPath);
            var profile = parse.GetValue(name)!;
            if (!config.Profiles.ContainsKey(profile))
            {
                throw new CliException(ExitCodes.NotFound, $"No profile '{profile}'. Run `telltail profiles list`.");
            }

            config.CurrentProfile = profile;
            config.Save(host.ConfigPath);
            await host.Error.WriteLineAsync($"Using profile '{profile}'.");
            return ExitCodes.Ok;
        });

        return new Command("profiles", "Saved servers and credentials.") { list, use };
    }
}
