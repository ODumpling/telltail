using System.Globalization;
using System.Net;
using TellTail.Core.Events;

namespace TellTail.Server;

/// <summary>The transport of a network listener (syslog, GELF).</summary>
public enum ListenerProtocol
{
    /// <summary>One message per datagram.</summary>
    Udp,

    /// <summary>A stream of framed messages.</summary>
    Tcp,

    /// <summary>The TCP framing inside TLS.</summary>
    Tls,
}

/// <summary>
/// One port of a network ingest format (<see cref="NetworkListeners{TOptions}"/>): what syslog and GELF listeners share.
/// </summary>
public abstract class ListenerOptions
{
    public ListenerProtocol Protocol { get; set; } = ListenerProtocol.Udp;

    /// <summary>Required. 0 takes any free port (logged at startup).</summary>
    public int? Port { get; set; }

    /// <summary>IP address to bind; unset is every address (IPv6 and IPv4).</summary>
    public string? Address { get; set; }

    /// <summary>Messages below this level are dropped on arrival.</summary>
    public string? MinimumLevel { get; set; }

    /// <summary>Added to every event (as text), overriding properties of the same name.</summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    /// <summary>The largest message taken, in bytes (what happens to a longer one depends on the format).</summary>
    public abstract int MaxMessageSize { get; set; }

    /// <summary>TCP and TLS: more connections at once are closed on arrival.</summary>
    public int MaxConnections { get; set; } = 100;

    /// <summary>TCP and TLS: a connection that completes no message for this long is closed.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// TCP and TLS: while more than half of the <see cref="MaxConnections"/> slots are taken, a connection that has
    /// completed no message this long after it opened (TLS: after its handshake) is closed, so silent connections can't
    /// hold every slot. Checked every this long until its first message; with slots to spare, a quiet connection stays
    /// until <see cref="IdleTimeout"/>.
    /// </summary>
    public TimeSpan FirstMessageTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>TLS: the server certificate.</summary>
    public ListenerCertificateOptions Certificate { get; set; } = new();

    /// <summary>The configuration key (<c>&lt;n&gt;</c>), for messages.</summary>
    internal string? Key { get; set; }

    /// <summary>The format's configuration section (<c>Ingest:Syslog</c>).</summary>
    internal abstract string SectionName { get; }

    internal string Setting(int index) => $"{SectionName}:Listeners:{Key ?? index.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// A TLS listener's certificate: a PFX file, or a PEM certificate with its key in <see cref="KeyPath"/>. Either may
/// hold the intermediate certificates too, which are sent with it.
/// </summary>
public sealed class ListenerCertificateOptions
{
    /// <summary>PFX or PEM file, relative to the content root.</summary>
    public string? Path { get; set; }

    /// <summary>PEM private key file (the certificate is then PEM).</summary>
    public string? KeyPath { get; set; }

    /// <summary>The PFX password, or the PEM key's.</summary>
    public string? Password { get; set; }

    internal bool IsSet => !string.IsNullOrWhiteSpace(Path) || !string.IsNullOrWhiteSpace(KeyPath) || !string.IsNullOrEmpty(Password);
}

/// <summary>Startup checks of what every <see cref="ListenerOptions"/> has, naming the listener and setting at fault.</summary>
internal static class ListenerValidation
{
    /// <summary>The longest timeout a <see cref="CancellationTokenSource"/> can take (about 49.7 days).</summary>
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// Adds the problems of <paramref name="listener"/> (at <paramref name="at"/>) to <paramref name="errors"/>; for
    /// <c>MaxMessageSize</c>, its range and that <paramref name="maxBufferedBytes"/> holds one message at its largest
    /// once parsed (<paramref name="maxEstimate"/>).
    /// </summary>
    public static void Validate(
        List<string> errors,
        string at,
        ListenerOptions listener,
        IHostEnvironment environment,
        (int Min, int Max) messageSize,
        string maxBufferedBytesSetting,
        long maxBufferedBytes,
        Func<int, IReadOnlyDictionary<string, string>, long> maxEstimate)
    {
        if (!Enum.IsDefined(listener.Protocol))
        {
            errors.Add($"{at}:Protocol must be Udp, Tcp or Tls.");
        }

        if (listener.Port is not { } port)
        {
            errors.Add($"{at}:Port is required.");
        }
        else if (port is < 0 or > IPEndPoint.MaxPort)
        {
            errors.Add($"{at}:Port must be 0 to {IPEndPoint.MaxPort}.");
        }

        if (!string.IsNullOrWhiteSpace(listener.Address) && !IPAddress.TryParse(listener.Address.Trim(), out _))
        {
            errors.Add($"{at}:Address '{listener.Address}' is not an IP address.");
        }

        if (!string.IsNullOrWhiteSpace(listener.MinimumLevel) && LogLevels.Rank(LogLevels.Normalize(listener.MinimumLevel)) is null)
        {
            errors.Add($"{at}:MinimumLevel '{listener.MinimumLevel}' is not a level ({string.Join(", ", LogLevels.All)}).");
        }

        if (listener.Properties.Keys.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add($"{at}:Properties names must not be empty.");
        }

        if (listener.MaxMessageSize < messageSize.Min || listener.MaxMessageSize > messageSize.Max)
        {
            errors.Add($"{at}:MaxMessageSize must be {messageSize.Min} to {messageSize.Max}.");
        }
        else if (maxBufferedBytes >= 1 && maxEstimate(listener.MaxMessageSize, listener.Properties) is var largest && maxBufferedBytes < largest)
        {
            errors.Add(
                $"{maxBufferedBytesSetting} ({maxBufferedBytes}) must be at least {largest}, the most one message of "
                + $"{at}:MaxMessageSize ({listener.MaxMessageSize} bytes) can take in memory once parsed.");
        }

        if (listener.MaxConnections < 1)
        {
            errors.Add($"{at}:MaxConnections must be at least 1.");
        }

        CheckTimeout(errors, $"{at}:IdleTimeout", listener.IdleTimeout);
        CheckTimeout(errors, $"{at}:FirstMessageTimeout", listener.FirstMessageTimeout);

        var certificate = listener.Certificate;
        if (listener.Protocol == ListenerProtocol.Tls)
        {
            if (string.IsNullOrWhiteSpace(certificate.Path))
            {
                errors.Add($"{at}:Certificate:Path is required for Tls.");
            }
            else if (!File.Exists(ResolvePath(environment, certificate.Path)))
            {
                errors.Add($"{at}:Certificate:Path '{certificate.Path}' does not exist.");
            }

            if (!string.IsNullOrWhiteSpace(certificate.KeyPath) && !File.Exists(ResolvePath(environment, certificate.KeyPath)))
            {
                errors.Add($"{at}:Certificate:KeyPath '{certificate.KeyPath}' does not exist.");
            }
        }
        else if (certificate.IsSet)
        {
            errors.Add($"{at}:Certificate is only used with Protocol Tls.");
        }
    }

    public static void CheckTimeout(List<string> errors, string setting, TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
        {
            errors.Add($"{setting} must be positive.");
        }
        else if (value > MaxTimeout)
        {
            errors.Add($"{setting} must be at most {MaxTimeout.ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture)} (about 49.7 days).");
        }
    }

    public static string ResolvePath(IHostEnvironment environment, string path) => Path.GetFullPath(path.Trim(), environment.ContentRootPath);

    /// <summary>
    /// Binds each item of <c>&lt;section&gt;:Listeners</c> on its own: the list binder skips an item with a value it
    /// can't convert (Protocol=quic), which would drop that listener silently. Binding one fails startup with the
    /// setting and value instead.
    /// </summary>
    public static List<T> Bind<T>(IConfiguration configuration, string section)
        where T : ListenerOptions, new() =>
    [
        .. configuration.GetSection($"{section}:Listeners").GetChildren().Select(child =>
        {
            var listener = child.Get<T>() ?? new();
            listener.Key = child.Key;
            return listener;
        }),
    ];
}
