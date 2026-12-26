using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TellTail.Server;

/// <summary>
/// The codes of authenticator apps (TOTP, RFC 6238), as every app reads them from a QR code: HMAC-SHA1, 6 digits, a new
/// code every 30 seconds. Keys are written in Base32 (RFC 4648, without padding), as apps take them typed in.
/// </summary>
internal static class Totp
{
    public const int Digits = 6;

    /// <summary>Bytes of a new key: 160 bits, as RFC 4226 recommends for HMAC-SHA1.</summary>
    public const int KeyLength = 20;

    public const int StepSeconds = 30;

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyLength);

    /// <summary>The time step <paramref name="time"/> is in: seconds since 1970 over <see cref="StepSeconds"/>.</summary>
    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>The code of <paramref name="key"/> for the time step <paramref name="step"/>.</summary>
    public static string Code(ReadOnlySpan<byte> key, long step)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, counter, hash);

        // Dynamic truncation (RFC 4226, 5.3).
        var offset = hash[^1] & 0x0f;
        var binary = BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7fffffff;
        return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The time step whose code <paramref name="code"/> (6 digits) is: the one <paramref name="now"/> is in, or the one before
    /// or after it, as phones' clocks drift; the latest when more match. Null for none. Every step is compared, in constant time.
    /// </summary>
    public static long? Match(ReadOnlySpan<byte> key, string code, DateTimeOffset now)
    {
        var typed = Encoding.ASCII.GetBytes(code);
        var current = StepAt(now);
        long? matched = null;
        for (var step = current + 1; step >= current - 1; step--)
        {
            var same = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, step)), typed);
            matched ??= same ? step : null;
        }

        return matched;
    }

    /// <summary>
    /// What an authenticator app reads from a QR code: <c>otpauth://totp/&lt;issuer&gt;:&lt;account&gt;?secret=…</c>, with the
    /// settings above spelled out (most apps assume them, a few need them).
    /// </summary>
    public static string Uri(string issuer, string account, ReadOnlySpan<byte> key)
    {
        var label = $"{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"otpauth://totp/{label}?secret={ToBase32(key)}&issuer={System.Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}");
    }

    public static string ToBase32(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            // Only the bits not yet written are kept.
            buffer = ((buffer & 0xff) << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                text.Append(Alphabet[(buffer >> (bits - 5)) & 0x1f]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            text.Append(Alphabet[(buffer << (5 - bits)) & 0x1f]);
        }

        return text.ToString();
    }
}
