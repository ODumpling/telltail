namespace TellTail.Ingest;

/// <summary>One message read from a stream (TCP or TLS); <see cref="Data"/> is valid until the next read.</summary>
/// <param name="Truncated">The message was longer than the reader's limit: <see cref="Data"/> is cut to it, or empty.</param>
public readonly record struct NetworkFrame(ReadOnlyMemory<byte> Data, bool Truncated);

/// <summary>Splits a stream into messages (<see cref="Syslog.SyslogFrameReader"/>, <see cref="Gelf.GelfFrameReader"/>).</summary>
public interface INetworkFrameReader : IDisposable
{
    /// <summary>The next message, or null at the end of the stream.</summary>
    ValueTask<NetworkFrame?> ReadAsync(CancellationToken cancellationToken = default);
}
