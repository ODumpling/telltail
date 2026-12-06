using System.Text;
using System.Text.RegularExpressions;
using TellTail.Agent.Inputs;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Agent;

public enum InputType
{
    File,
    Journal,
    EventLog,
}

/// <summary>An input's settings, checked: <see cref="Unsupported"/> says why it can't run on this platform (it is skipped).</summary>
internal sealed record InputSettings(
    string Name, InputType Type, InputOptions Options, Encoding Encoding, Regex? StartPattern, string? MinimumLevel, bool StartAtEnd, string? Unsupported);

/// <summary>The agent's settings, checked and resolved (<see cref="Load"/>).</summary>
internal sealed record AgentConfig(
    ShippingTarget Target,
    AgentServerOptions Server,
    string DataPath,
    long MaxBufferBytes,
    string? HostName,
    IReadOnlyList<InputSettings> Inputs)
{
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Type", "Content-Length", "Content-Encoding", "Transfer-Encoding", "Connection", "Keep-Alive",
        "Proxy-Connection", "Upgrade", "Expect", "TE", "Trailer", "User-Agent", "Cookie",
    };

    /// <summary>Checks <paramref name="options"/>; null with <paramref name="errors"/> when they can't be used.</summary>
    /// <param name="baseDirectory">What a relative <see cref="AgentOptions.DataPath"/> is resolved against.</param>
    public static AgentConfig? Load(AgentOptions options, string baseDirectory, out List<string> errors)
    {
        errors = [];
        var server = options.Server;
        ShippingKind? kind = server.Kind?.Trim().ToLowerInvariant() switch
        {
            "otlp" => ShippingKind.Otlp,
            "clef" => ShippingKind.Clef,
            _ => null,
        };
        if (kind is null)
        {
            errors.Add("Agent:Server:Kind must be otlp or clef.");
        }

        string? url = null;
        if (string.IsNullOrWhiteSpace(server.Url))
        {
            errors.Add("Agent:Server:Url is required: the server's address, such as http://telltail.example.com:5341.");
        }
        else if ((url = ShippingTarget.NormalizeUrl(server.Url.Trim(), kind ?? ShippingKind.Otlp, out var urlError)) is null)
        {
            errors.Add($"Agent:Server:Url: {urlError}");
        }

        var header = string.IsNullOrWhiteSpace(server.ApiKeyHeader) ? null : server.ApiKeyHeader.Trim();
        if (header is not null && (!IsToken(header) || ReservedHeaders.Contains(header)))
        {
            errors.Add("Agent:Server:ApiKeyHeader must be a header name HTTP doesn't set itself, such as X-Api-Key.");
        }

        if (server.MaxBatchEvents < 1 || server.MaxBatchBytes < 1)
        {
            errors.Add("Agent:Server:MaxBatchEvents and MaxBatchBytes must be positive.");
        }

        if (server.RequestTimeout <= TimeSpan.Zero || server.RetryDelay <= TimeSpan.Zero || server.MaxRetryDelay < server.RetryDelay)
        {
            errors.Add("Agent:Server:RequestTimeout and RetryDelay must be positive, and MaxRetryDelay at least RetryDelay.");
        }

        if (options.MaxBufferBytes < AgentOptions.MinBufferBytes)
        {
            errors.Add($"Agent:MaxBufferBytes must be at least {AgentOptions.MinBufferBytes} (1 MiB).");
        }

        if (string.IsNullOrWhiteSpace(options.DataPath))
        {
            errors.Add("Agent:DataPath is required.");
        }

        var inputs = new List<InputSettings>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < options.Inputs.Count; i++)
        {
            if (LoadInput(options.Inputs[i], i, errors) is { } input)
            {
                if (!names.Add(input.Name))
                {
                    errors.Add($"Agent:Inputs:{i}: another input is named {input.Name}; give each a unique Name.");
                }

                inputs.Add(input);
            }
        }

        if (options.Inputs.Count == 0)
        {
            errors.Add("Agent:Inputs is empty: add a file, journal or eventlog input.");
        }

        if (errors.Count > 0)
        {
            return null;
        }

        var dataPath = Path.GetFullPath(Path.Combine(baseDirectory, options.DataPath));
        var hostName = options.HostName is null ? System.Environment.MachineName : options.HostName.Trim();
        return new AgentConfig(
            new ShippingTarget(kind!.Value, url!, string.IsNullOrEmpty(server.ApiKey) ? null : server.ApiKey, header),
            server,
            dataPath,
            options.MaxBufferBytes,
            hostName.Length == 0 ? null : hostName,
            inputs);
    }

    private static InputSettings? LoadInput(InputOptions input, int index, List<string> errors)
    {
        var at = $"Agent:Inputs:{index}";
        InputType? type = input.Type?.Trim().ToLowerInvariant() switch
        {
            "file" => InputType.File,
            "journal" => InputType.Journal,
            "eventlog" => InputType.EventLog,
            _ => null,
        };
        if (type is null)
        {
            errors.Add($"{at}:Type must be file, journal or eventlog.");
            return null;
        }

        var name = string.IsNullOrWhiteSpace(input.Name) ? $"{type.Value.ToString().ToLowerInvariant()}-{index}" : input.Name.Trim();
        if (name.Length > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') || name.Trim('.').Length == 0)
        {
            errors.Add($"{at}:Name must be 1–64 letters, digits, '.', '_' or '-'.");
        }

        at = $"{at} ({name})";
        var startAt = input.StartAt?.Trim().ToLowerInvariant();
        if (startAt is not ("end" or "beginning"))
        {
            errors.Add($"{at}:StartAt must be end or beginning.");
        }

        string? minimumLevel = null;
        if (!string.IsNullOrWhiteSpace(input.MinimumLevel))
        {
            minimumLevel = LogLevels.Normalize(input.MinimumLevel);
            if (LogLevels.Rank(minimumLevel) is null)
            {
                errors.Add($"{at}:MinimumLevel must be one of {string.Join(", ", LogLevels.All)}.");
            }
        }

        if (input.PollInterval <= TimeSpan.Zero)
        {
            errors.Add($"{at}:PollInterval must be positive.");
        }

        var encoding = System.Text.Encoding.UTF8;
        Regex? startPattern = null;
        string? unsupported = null;
        switch (type)
        {
            case InputType.File:
                if (input.Paths.Count == 0 || input.Paths.Any(string.IsNullOrWhiteSpace))
                {
                    errors.Add($"{at}:Paths needs at least one file path or glob.");
                }

                foreach (var path in input.Paths.Where(p => !string.IsNullOrWhiteSpace(p)))
                {
                    if (!Path.IsPathFullyQualified(path.Trim()))
                    {
                        errors.Add($"{at}:Paths: {path} must be an absolute path.");
                    }
                    else if (Glob.Parse(path.Trim()) is null)
                    {
                        errors.Add($"{at}:Paths: {path} has wildcards in its first folder; start it with a folder that exists.");
                    }
                }

                if (input.Format?.Trim().ToLowerInvariant() is not ("auto" or "json" or "plain"))
                {
                    errors.Add($"{at}:Format must be auto, json or plain.");
                }

                try
                {
                    encoding = TextEncodings.Get(input.Encoding);
                }
                catch (ArgumentException)
                {
                    errors.Add($"{at}:Encoding {input.Encoding} isn't a known text encoding.");
                }

                if (input.MaxLineBytes < 64)
                {
                    errors.Add($"{at}:MaxLineBytes must be at least 64.");
                }

                var multiline = input.Multiline;
                if (multiline.MaxLines < 1 || multiline.MaxBytes < 64 || multiline.Timeout <= TimeSpan.Zero)
                {
                    errors.Add($"{at}:Multiline: MaxLines must be positive, MaxBytes at least 64 and Timeout positive.");
                }

                if (!string.IsNullOrEmpty(multiline.StartPattern))
                {
                    try
                    {
                        startPattern = new Regex(multiline.StartPattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                    }
                    catch (ArgumentException ex)
                    {
                        errors.Add($"{at}:Multiline:StartPattern isn't a valid regex: {ex.Message}");
                    }
                }

                break;
            case InputType.Journal:
                if (!OperatingSystem.IsLinux())
                {
                    unsupported = "the system journal is read on Linux only";
                }

                if (input.Units.Concat(input.Identifiers).Any(string.IsNullOrWhiteSpace)
                    || input.Matches.Any(m => m.IndexOf('=', StringComparison.Ordinal) <= 0 && m != "+"))
                {
                    errors.Add($"{at}: Units and Identifiers can't be empty, and each of Matches is FIELD=value (or +).");
                }

                break;
            case InputType.EventLog:
                if (!OperatingSystem.IsWindows())
                {
                    unsupported = "the event log is read on Windows only";
                }

                if (input.Channels.Count == 0 || input.Channels.Any(string.IsNullOrWhiteSpace))
                {
                    errors.Add($"{at}:Channels needs at least one channel, such as Application or System.");
                }

                break;
        }

        return new InputSettings(name, type.Value, input, encoding, startPattern, minimumLevel, startAt != "beginning", unsupported);
    }

    private static bool IsToken(string header) =>
        header.All(c => c < 0x7F && c > 0x20 && "\"(),/:;<=>?@[\\]{}".IndexOf(c, StringComparison.Ordinal) < 0);
}

/// <summary>Text encodings by name, code pages included.</summary>
internal static class TextEncodings
{
    static TextEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <exception cref="ArgumentException">Not a known encoding.</exception>
    public static Encoding Get(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        null or "" or "utf-8" or "utf8" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        "utf-16" or "utf-16le" or "utf16" or "unicode" => Encoding.Unicode,
        "utf-16be" => Encoding.BigEndianUnicode,
        "latin1" or "iso-8859-1" => Encoding.Latin1,
        var other => Encoding.GetEncoding(other),
    };
}
