using System.Globalization;
using System.Net;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Ingest.Syslog;

namespace TellTail.Server;

/// <summary>Syslog ingest, bound from <c>Ingest:Syslog</c>: no listeners (off) by default.</summary>
public sealed class SyslogOptions
{
    public const string SectionName = "Ingest:Syslog";

    public const long DefaultMaxBufferedBytes = 64 * 1024 * 1024;

    /// <summary>The ports to listen on; read at startup.</summary>
    public List<SyslogListenerOptions> Listeners { get; set; } = [];

    /// <summary>
    /// Roughly how much memory messages received but not yet queued for storage may take (estimated from the parsed
    /// events), across listeners; past it, TCP and TLS stop being read and UDP datagrams are dropped. At least the most
    /// one message of each listener's <see cref="SyslogListenerOptions.MaxMessageSize"/> can take.
    /// </summary>
    public long MaxBufferedBytes { get; set; } = DefaultMaxBufferedBytes;
}

/// <summary>The transport of a syslog listener.</summary>
public enum SyslogProtocol
{
    /// <summary>RFC 5426: one message per datagram.</summary>
    Udp,

    /// <summary>RFC 6587: octet-counted or line-delimited messages.</summary>
    Tcp,

    /// <summary>RFC 5425 framing (as TCP) inside TLS.</summary>
    Tls,
}

/// <summary>One syslog port (<c>Ingest:Syslog:Listeners:&lt;n&gt;</c>).</summary>
public sealed class SyslogListenerOptions
{
    public const int DefaultMaxMessageSize = 64 * 1024;

    public SyslogProtocol Protocol { get; set; } = SyslogProtocol.Udp;

    /// <summary>Required. 0 takes any free port (logged at startup).</summary>
    public int? Port { get; set; }

    /// <summary>IP address to bind; unset is every address (IPv6 and IPv4).</summary>
    public string? Address { get; set; }

    public SyslogFormat Format { get; set; } = SyslogFormat.Auto;

    /// <summary>
    /// The time zone (IANA or Windows id) of timestamps that carry no offset: RFC 3164's, and ISO 8601 ones without one.
    /// </summary>
    public string TimeZone { get; set; } = "UTC";

    /// <summary>Messages below this level are dropped on arrival.</summary>
    public string? MinimumLevel { get; set; }

    /// <summary>Added to every event (as text), overriding properties of the same name.</summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    /// <summary>Longer messages are cut to this many bytes.</summary>
    public int MaxMessageSize { get; set; } = DefaultMaxMessageSize;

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
    public SyslogCertificateOptions Certificate { get; set; } = new();

    /// <summary>The configuration key (<c>&lt;n&gt;</c>), for messages.</summary>
    internal string? Key { get; set; }

    internal string Setting(int index) => $"{SyslogOptions.SectionName}:Listeners:{Key ?? index.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The <see cref="TimeZone"/>, or null when it is not a known zone.</summary>
    internal TimeZoneInfo? FindTimeZone()
    {
        if (string.IsNullOrWhiteSpace(TimeZone))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(TimeZone.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }
}

/// <summary>
/// A TLS listener's certificate: a PFX file, or a PEM certificate with its key in <see cref="KeyPath"/>. Either may
/// hold the intermediate certificates too, which are sent with it.
/// </summary>
public sealed class SyslogCertificateOptions
{
    /// <summary>PFX or PEM file, relative to the content root.</summary>
    public string? Path { get; set; }

    /// <summary>PEM private key file (the certificate is then PEM).</summary>
    public string? KeyPath { get; set; }

    /// <summary>The PFX password, or the PEM key's.</summary>
    public string? Password { get; set; }

    internal bool IsSet => !string.IsNullOrWhiteSpace(Path) || !string.IsNullOrWhiteSpace(KeyPath) || !string.IsNullOrEmpty(Password);
}

/// <summary>Checks <see cref="SyslogOptions"/> at startup, naming the listener and setting at fault.</summary>
internal sealed class SyslogOptionsValidator(IHostEnvironment environment) : IValidateOptions<SyslogOptions>
{
    internal const int MaxMessageSizeLimit = 1024 * 1024;

    /// <summary>RFC 5424 receivers must take messages of at least this many bytes.</summary>
    internal const int MinMessageSize = 480;

    /// <summary>The longest timeout a <see cref="CancellationTokenSource"/> can take (about 49.7 days).</summary>
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public ValidateOptionsResult Validate(string? name, SyslogOptions options)
    {
        var errors = new List<string>();
        if (options.MaxBufferedBytes < 1)
        {
            errors.Add($"{SyslogOptions.SectionName}:MaxBufferedBytes must be positive.");
        }

        for (var i = 0; i < options.Listeners.Count; i++)
        {
            var listener = options.Listeners[i];
            var at = listener.Setting(i);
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

            if (!Enum.IsDefined(listener.Format))
            {
                errors.Add($"{at}:Format must be Auto, Rfc5424 (5424) or Rfc3164 (3164).");
            }

            if (listener.FindTimeZone() is null)
            {
                errors.Add($"{at}:TimeZone '{listener.TimeZone}' is not a known time zone (an IANA or Windows id, such as Europe/Berlin or UTC).");
            }

            if (!string.IsNullOrWhiteSpace(listener.MinimumLevel) && LogLevels.Rank(LogLevels.Normalize(listener.MinimumLevel)) is null)
            {
                errors.Add($"{at}:MinimumLevel '{listener.MinimumLevel}' is not a level ({string.Join(", ", LogLevels.All)}).");
            }

            if (listener.Properties.Keys.Any(string.IsNullOrWhiteSpace))
            {
                errors.Add($"{at}:Properties names must not be empty.");
            }

            if (listener.MaxMessageSize is < MinMessageSize or > MaxMessageSizeLimit)
            {
                errors.Add($"{at}:MaxMessageSize must be {MinMessageSize} to {MaxMessageSizeLimit}.");
            }
            else if (options.MaxBufferedBytes >= 1
                && SyslogByteBudget.MaxEstimate(listener.MaxMessageSize, listener.Properties) is var largest && options.MaxBufferedBytes < largest)
            {
                errors.Add(
                    $"{SyslogOptions.SectionName}:MaxBufferedBytes ({options.MaxBufferedBytes}) must be at least {largest}, the most one message of "
                    + $"{at}:MaxMessageSize ({listener.MaxMessageSize} bytes) can take in memory once parsed.");
            }

            if (listener.MaxConnections < 1)
            {
                errors.Add($"{at}:MaxConnections must be at least 1.");
            }

            CheckTimeout(errors, $"{at}:IdleTimeout", listener.IdleTimeout);
            CheckTimeout(errors, $"{at}:FirstMessageTimeout", listener.FirstMessageTimeout);

            var certificate = listener.Certificate;
            if (listener.Protocol == SyslogProtocol.Tls)
            {
                if (string.IsNullOrWhiteSpace(certificate.Path))
                {
                    errors.Add($"{at}:Certificate:Path is required for Tls.");
                }
                else if (!File.Exists(ResolvePath(certificate.Path)))
                {
                    errors.Add($"{at}:Certificate:Path '{certificate.Path}' does not exist.");
                }

                if (!string.IsNullOrWhiteSpace(certificate.KeyPath) && !File.Exists(ResolvePath(certificate.KeyPath)))
                {
                    errors.Add($"{at}:Certificate:KeyPath '{certificate.KeyPath}' does not exist.");
                }
            }
            else if (certificate.IsSet)
            {
                errors.Add($"{at}:Certificate is only used with Protocol Tls.");
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    internal string ResolvePath(string path) => Path.GetFullPath(path.Trim(), environment.ContentRootPath);

    private static void CheckTimeout(List<string> errors, string setting, TimeSpan value)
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
}
