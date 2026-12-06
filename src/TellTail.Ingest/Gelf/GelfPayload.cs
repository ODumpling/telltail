using System.IO.Compression;

namespace TellTail.Ingest.Gelf;

/// <summary>Why a GELF payload could not be read.</summary>
public enum GelfPayloadError
{
    None,

    /// <summary>The message (decompressed) is larger than the limit.</summary>
    TooLarge,

    /// <summary>Compressed data that doesn't decompress.</summary>
    Invalid,
}

/// <summary>
/// A GELF payload (a UDP datagram or reassembled chunked message, or an HTTP body): GZIP (starts <c>1f 8b</c>), ZLIB
/// (<c>78</c> and a valid header check) or uncompressed JSON. Decompression stops at the limit, so a small compressed
/// payload can't expand without bound.
/// </summary>
public static class GelfPayload
{
    /// <summary>The JSON of <paramref name="payload"/>, decompressed if it is, at most <paramref name="maxSize"/> bytes.</summary>
    public static GelfPayloadError TryDecode(ReadOnlyMemory<byte> payload, int maxSize, out ReadOnlyMemory<byte> json)
    {
        json = default;
        var span = payload.Span;
        if (IsGzip(span) || IsZlib(span))
        {
            using var compressed = new MemoryStream(payload.ToArray(), writable: false);
            using Stream decompressor = IsGzip(span)
                ? new GZipStream(compressed, CompressionMode.Decompress)
                : new ZLibStream(compressed, CompressionMode.Decompress);
            try
            {
                return Read(decompressor, maxSize, out json);
            }
            catch (InvalidDataException)
            {
                return GelfPayloadError.Invalid;
            }
        }

        if (payload.Length > maxSize)
        {
            return GelfPayloadError.TooLarge;
        }

        json = payload;
        return GelfPayloadError.None;
    }

    /// <summary>GZIP: the magic bytes <c>1f 8b</c>.</summary>
    public static bool IsGzip(ReadOnlySpan<byte> payload) => payload.Length >= 2 && payload[0] == 0x1f && payload[1] == 0x8b;

    /// <summary>ZLIB (RFC 1950): deflate (<c>78</c>, a 32K window) with a valid header check (no JSON starts this way).</summary>
    public static bool IsZlib(ReadOnlySpan<byte> payload) =>
        payload.Length >= 2 && payload[0] == 0x78 && ((payload[0] << 8) | payload[1]) % 31 == 0;

    /// <summary>Reads <paramref name="stream"/> to its end, failing past <paramref name="maxSize"/> bytes.</summary>
    public static GelfPayloadError Read(Stream stream, int maxSize, out ReadOnlyMemory<byte> data)
    {
        data = default;
        var buffer = new byte[Math.Min(maxSize + 1, 16 * 1024)];
        var length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                if (length > maxSize)
                {
                    return GelfPayloadError.TooLarge;
                }

                Array.Resize(ref buffer, (int)Math.Min((long)maxSize + 1, buffer.Length * 2L));
            }

            var read = stream.Read(buffer, length, buffer.Length - length);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        if (length > maxSize)
        {
            return GelfPayloadError.TooLarge;
        }

        data = buffer.AsMemory(0, length);
        return GelfPayloadError.None;
    }
}
