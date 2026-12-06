using System.CommandLine;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TellTail.Cli;

/// <summary>The options every command takes: where the server is and how to sign in.</summary>
public sealed class GlobalOptions
{
    public Option<string?> Server { get; } = new("--server")
    {
        Description = "The server's address, such as https://logs.example.com (default: TELLTAIL_SERVER, then the profile's)",
        Recursive = true,
    };

    public Option<string?> Token { get; } = new("--token")
    {
        Description = "An access token (ttu_...) or API key (default: TELLTAIL_TOKEN, then the profile's); for login, '-' asks for it or reads standard input",
        Recursive = true,
    };

    public Option<string?> Profile { get; } = new("--profile")
    {
        Description = "The saved profile to use (default: TELLTAIL_PROFILE, then the current one)",
        Recursive = true,
    };
}

/// <summary>
/// The server and credential a command uses: <c>--server</c>/<c>--token</c>, else <c>TELLTAIL_SERVER</c>/<c>TELLTAIL_TOKEN</c>,
/// else the profile's. A profile's token is only sent to that profile's own server.
/// </summary>
public sealed partial class CliContext
{
    private CliContext(CliHost host, CliConfig config, string profileName, Uri? server, string? token)
    {
        Host = host;
        Config = config;
        ProfileName = profileName;
        ServerOrNull = server;
        Token = token;
    }

    public CliHost Host { get; }

    public CliConfig Config { get; }

    public string ProfileName { get; }

    public Uri? ServerOrNull { get; }

    public Uri Server => ServerOrNull ?? throw CliException.Usage(
        "No server: pass --server, set TELLTAIL_SERVER, or run `telltail login --server <url>` once.");

    public string? Token { get; }

    public CliProfile? Profile => Config.Profiles.GetValueOrDefault(ProfileName);

    public static CliContext Resolve(CliHost host, GlobalOptions options, ParseResult parse)
    {
        var config = CliConfig.Load(host.ConfigPath);
        var profileName = parse.GetValue(options.Profile) is { Length: > 0 } named ? named
            : host.GetEnvironmentVariable("TELLTAIL_PROFILE") is { Length: > 0 } fromEnv ? fromEnv
            : config.CurrentProfile ?? CliConfig.DefaultProfile;
        var profile = config.Profiles.GetValueOrDefault(profileName);

        var serverText = parse.GetValue(options.Server) is { Length: > 0 } given ? given
            : host.GetEnvironmentVariable("TELLTAIL_SERVER") is { Length: > 0 } env ? env
            : profile?.Server;
        var server = serverText is null ? null : ParseServer(serverText);

        var token = parse.GetValue(options.Token) is { Length: > 0 } t ? t
            : host.GetEnvironmentVariable("TELLTAIL_TOKEN") is { Length: > 0 } envToken ? envToken
            : profile?.Server is { } profileServer && server is not null && ParseServer(profileServer) == server ? profile.Token
            : null;
        return new CliContext(host, config, profileName, server, token);
    }

    public ApiClient Api() => new(Host, Server, Token);

    /// <summary>An absolute http(s) URL, as the base address API paths resolve against (always ending in <c>/</c>).</summary>
    public static Uri ParseServer(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw CliException.Usage($"Invalid server address '{text}': use an http:// or https:// URL, such as http://localhost:5341.");
        }

        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw CliException.Usage($"Invalid server address '{text}': no credentials, query or fragment.");
        }

        return uri.AbsolutePath.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
    }

    /// <summary>
    /// A time option: ISO 8601 (no offset means UTC), <c>now</c>, or a duration ago (<c>90s</c>, <c>15m</c>, <c>2h</c>,
    /// <c>7d</c>, <c>2w</c>).
    /// </summary>
    public static DateTimeOffset? ParseTime(string? text, DateTimeOffset now, string option)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        if (text.Equals("now", StringComparison.OrdinalIgnoreCase))
        {
            return now;
        }

        if (TryParseDuration(text, out var ago))
        {
            return now - ago;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
        {
            return time;
        }

        throw CliException.Usage($"{option}: expected an ISO 8601 time (2026-12-06T10:00:00Z), 'now' or a duration ago (15m, 2h, 7d), not '{text}'.");
    }

    /// <summary><c>90s</c>, <c>15m</c>, <c>2h</c>, <c>7d</c>, <c>2w</c>.</summary>
    public static bool TryParseDuration(string text, out TimeSpan duration)
    {
        duration = default;
        var match = Duration().Match(text.Trim());
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount))
        {
            return false;
        }

        duration = match.Groups[2].Value switch
        {
            "s" => TimeSpan.FromSeconds(amount),
            "m" => TimeSpan.FromMinutes(amount),
            "h" => TimeSpan.FromHours(amount),
            "d" => TimeSpan.FromDays(amount),
            _ => TimeSpan.FromDays(amount * 7),
        };
        return duration > TimeSpan.Zero;
    }

    /// <summary><c>1,4</c> → the ids (validated), or null.</summary>
    public static int[]? ParseSignals(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var ids = new List<int>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                throw CliException.Usage($"--signals: expected signal ids such as 1,4, not '{text}'.");
            }

            ids.Add(id);
        }

        return [.. ids];
    }

    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)?)(s|m|h|d|w)$", RegexOptions.CultureInvariant)]
    private static partial Regex Duration();
}

/// <summary>The <c>--from</c>, <c>--to</c> and <c>--range</c> options of search and query.</summary>
public sealed class TimeRangeOptions
{
    public Option<string?> From { get; } = new("--from") { Description = "Start (inclusive): ISO 8601, or a duration ago such as 2h" };

    public Option<string?> To { get; } = new("--to") { Description = "End (exclusive): ISO 8601, 'now', or a duration ago" };

    public Option<string?> Range { get; } = new("--range") { Description = "The last stretch of time, such as 15m, 1h or 7d (instead of --from)" };

    public void AddTo(Command command)
    {
        command.Options.Add(From);
        command.Options.Add(To);
        command.Options.Add(Range);
    }

    public (DateTimeOffset? From, DateTimeOffset? To) Resolve(ParseResult parse, DateTimeOffset now)
    {
        var range = parse.GetValue(Range);
        var from = parse.GetValue(From);
        if (range is not null)
        {
            if (from is not null)
            {
                throw CliException.Usage("Use --range or --from, not both.");
            }

            if (!CliContext.TryParseDuration(range, out var span))
            {
                throw CliException.Usage($"--range: expected a duration such as 15m, 1h or 7d, not '{range}'.");
            }

            return (now - span, CliContext.ParseTime(parse.GetValue(To), now, "--to"));
        }

        return (CliContext.ParseTime(from, now, "--from"), CliContext.ParseTime(parse.GetValue(To), now, "--to"));
    }
}
