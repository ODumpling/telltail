using Microsoft.Extensions.Options;

namespace TellTail.Server;

/// <summary>GELF ingest, bound from <c>Ingest:Gelf</c>: no listeners (off) by default; <c>POST /ingest/gelf</c> is always on.</summary>
public sealed class GelfOptions
{
    public const string SectionName = "Ingest:Gelf";

    public const long DefaultMaxBufferedBytes = 64 * 1024 * 1024;

    /// <summary>The ports to listen on; read at startup.</summary>
    public List<GelfListenerOptions> Listeners { get; set; } = [];

    /// <summary>
    /// Roughly how much memory messages received over the GELF listeners but not yet queued for storage may take
    /// (estimated from the parsed events), across listeners (apart from syslog's); past it, TCP and TLS stop being read
    /// and UDP datagrams are dropped. At least the most one message of each listener's
    /// <see cref="GelfListenerOptions.MaxMessageSize"/> can take.
    /// </summary>
    public long MaxBufferedBytes { get; set; } = DefaultMaxBufferedBytes;

    /// <summary><c>POST /ingest/gelf</c>: the largest message taken, in bytes (decompressed); a larger one is 413.</summary>
    public int HttpMaxMessageSize { get; set; } = GelfListenerOptions.DefaultMaxMessageSize;
}

/// <summary>
/// One GELF port (<c>Ingest:Gelf:Listeners:&lt;n&gt;</c>): UDP (one message per datagram, possibly compressed or
/// chunked), TCP (NUL-delimited) or TLS (the same inside TLS).
/// </summary>
public sealed class GelfListenerOptions : ListenerOptions
{
    public const int DefaultMaxMessageSize = 1024 * 1024;

    /// <summary>
    /// The default <see cref="MaxMessageSize"/> of UDP listeners: lower, as a small compressed datagram from anyone who
    /// can reach the port may expand to it.
    /// </summary>
    public const int DefaultUdpMaxMessageSize = 128 * 1024;

    private int? _maxMessageSize;

    /// <summary>
    /// The largest message taken, in bytes: decompressed, and for a chunked UDP message also its chunks together.
    /// Larger messages are dropped (counted). Unset: <see cref="DefaultUdpMaxMessageSize"/> for UDP,
    /// <see cref="DefaultMaxMessageSize"/> for TCP and TLS.
    /// </summary>
    public override int MaxMessageSize
    {
        get => _maxMessageSize ?? (Protocol == ListenerProtocol.Udp ? DefaultUdpMaxMessageSize : DefaultMaxMessageSize);
        set => _maxMessageSize = value;
    }

    internal override string SectionName => GelfOptions.SectionName;
}

/// <summary>Checks <see cref="GelfOptions"/> at startup, naming the listener and setting at fault.</summary>
internal sealed class GelfOptionsValidator(IHostEnvironment environment) : IValidateOptions<GelfOptions>
{
    internal const int MinMessageSize = 1024;

    internal const int MaxMessageSizeLimit = 8 * 1024 * 1024;

    public ValidateOptionsResult Validate(string? name, GelfOptions options)
    {
        var errors = new List<string>();
        if (options.MaxBufferedBytes < 1)
        {
            errors.Add($"{GelfOptions.SectionName}:MaxBufferedBytes must be positive.");
        }

        if (options.HttpMaxMessageSize is < MinMessageSize or > MaxMessageSizeLimit)
        {
            errors.Add($"{GelfOptions.SectionName}:HttpMaxMessageSize must be {MinMessageSize} to {MaxMessageSizeLimit}.");
        }

        for (var i = 0; i < options.Listeners.Count; i++)
        {
            var listener = options.Listeners[i];
            ListenerValidation.Validate(
                errors, listener.Setting(i), listener, environment, (MinMessageSize, MaxMessageSizeLimit),
                $"{GelfOptions.SectionName}:MaxBufferedBytes", options.MaxBufferedBytes, GelfListeners.MaxEstimate);
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
