using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace TellTail.Server;

/// <summary>Security identifiers (SIDs) as Active Directory stores them, on any platform.</summary>
internal static class SecurityIdentifiers
{
    /// <summary>
    /// The text form (<c>S-1-5-21-1004336348-1177238915-682003330-1104</c>) of a binary SID (MS-DTYP 2.4.2.2: revision 1,
    /// the sub-authority count, a 6-byte big-endian identifier authority, then that many 4-byte little-endian
    /// sub-authorities, and nothing more), or null when <paramref name="sid"/> isn't one. The authority is decimal below
    /// 2^32, else <c>0x</c> and 12 hex digits (MS-DTYP 2.4.2.1).
    /// </summary>
    public static string? FromBinary(ReadOnlySpan<byte> sid)
    {
        if (sid.Length < 8 || sid[0] != 1 || sid[1] > 15 || sid.Length != 8 + (4 * sid[1]))
        {
            return null;
        }

        ulong authority = 0;
        foreach (var b in sid[2..8])
        {
            authority = (authority << 8) | b;
        }

        var text = new StringBuilder("S-1-");
        text.Append(authority < 1UL << 32 ? authority.ToString(CultureInfo.InvariantCulture) : $"0x{authority:X12}");
        for (var i = 0; i < sid[1]; i++)
        {
            text.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(sid.Slice(8 + (4 * i), 4)).ToString(CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    /// <summary>The binary form of a text SID (for tests and fakes): the inverse of <see cref="FromBinary"/>.</summary>
    public static byte[] ToBinary(string sid)
    {
        var parts = sid.Split('-');
        if (parts.Length < 3 || parts[0] != "S" || parts[1] != "1" || parts.Length - 3 > 15)
        {
            throw new FormatException($"'{sid}' isn't a SID.");
        }

        var authority = parts[2].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(parts[2][2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : ulong.Parse(parts[2], CultureInfo.InvariantCulture);
        var bytes = new byte[8 + (4 * (parts.Length - 3))];
        bytes[0] = 1;
        bytes[1] = (byte)(parts.Length - 3);
        for (var i = 0; i < 6; i++)
        {
            bytes[7 - i] = (byte)(authority >> (8 * i));
        }

        for (var i = 3; i < parts.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8 + (4 * (i - 3))), uint.Parse(parts[i], CultureInfo.InvariantCulture));
        }

        return bytes;
    }
}
