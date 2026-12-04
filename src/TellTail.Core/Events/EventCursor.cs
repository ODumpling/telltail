using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace TellTail.Core.Events;

/// <summary>
/// Keyset position in an event order (<see cref="EventOrder"/>, by <c>(timestamp, id)</c>): the last event of a page.
/// The next page holds the events strictly after it in the same order.
/// </summary>
/// <remarks>
/// Serialized as an opaque base64url token (version byte, UTC ticks, id). A token is a position, not a grant:
/// a forged one only moves the page start, every other search condition still applies.
/// </remarks>
public readonly record struct EventCursor(DateTimeOffset Timestamp, Guid Id)
{
    private const byte Version = 1;
    private const int ByteLength = 1 + sizeof(long) + 16;

    public static EventCursor From(LogEvent e) => new(e.Timestamp, e.Id);

    public override string ToString()
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        bytes[0] = Version;
        BinaryPrimitives.WriteInt64BigEndian(bytes[1..], Timestamp.UtcTicks);
        Id.TryWriteBytes(bytes[9..], bigEndian: true, out _);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Parses a token from <see cref="ToString"/>; false for anything malformed.</summary>
    public static bool TryParse(string? token, [NotNullWhen(true)] out EventCursor? cursor)
    {
        cursor = null;
        if (token is null || token.Length != 34)
        {
            return false;
        }

        var base64 = token.Replace('-', '+').Replace('_', '/') + "==";
        Span<byte> bytes = stackalloc byte[ByteLength + 2];
        if (!Convert.TryFromBase64String(base64, bytes, out var written) || written != ByteLength || bytes[0] != Version)
        {
            return false;
        }

        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes[1..]);
        if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        var parsed = new EventCursor(new DateTimeOffset(ticks, TimeSpan.Zero), new Guid(bytes[9..ByteLength], bigEndian: true));

        // One spelling per position: rejects tokens with stray low bits in the last character.
        if (parsed.ToString() != token)
        {
            return false;
        }

        cursor = parsed;
        return true;
    }
}
