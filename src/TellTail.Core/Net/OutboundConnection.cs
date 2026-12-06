using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace TellTail.Core.Net;

/// <summary>
/// The connect step for <see cref="SocketsHttpHandler.ConnectCallback"/> of a handler whose requests
/// <see cref="OutboundAddressPolicy"/> guards: resolves the host and connects only to addresses the policy allows,
/// so the check holds for every connection (redirects and DNS changes included).
/// </summary>
public static class OutboundConnection
{
    /// <summary>
    /// Connects to <paramref name="context"/>'s host; throws <see cref="OutboundAddressBlockedException"/> if it resolves
    /// only to addresses the policy blocks (or to none). DNS and socket errors are thrown as they are.
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(OutboundAddressPolicy policy, SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);
        var allowed = addresses.Where(a => policy.Check(a) is null).ToArray();
        if (allowed.Length == 0)
        {
            var reason = addresses.Length == 0 ? $"{host} did not resolve." : policy.Check(addresses[0]);
            throw new OutboundAddressBlockedException($"Blocked: {reason}");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The <see cref="OutboundAddressBlockedException"/> in <paramref name="exception"/>'s inner exceptions, if any.</summary>
    public static OutboundAddressBlockedException? Blocked(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is OutboundAddressBlockedException blocked)
            {
                return blocked;
            }
        }

        return null;
    }
}

/// <summary>The host resolved only to addresses <see cref="OutboundAddressPolicy"/> blocks.</summary>
public sealed class OutboundAddressBlockedException(string message) : IOException(message);
