namespace TellTail.Server;

/// <summary>What a browser's <c>Authorization: Negotiate</c> token offers, as far as Windows sign-in needs to know.</summary>
internal enum NegotiateTokenKind
{
    /// <summary>
    /// A Kerberos AP-REQ: bare (a GSS-API token with a Kerberos OID), or in a SPNEGO <c>NegTokenInit</c> whose preferred
    /// mechanism is Kerberos and whose optimistic token is that AP-REQ (or a <c>NegTokenResp</c> carrying one).
    /// </summary>
    Kerberos,

    /// <summary>NTLM (a message anywhere in it), or SPNEGO that prefers or carries another mechanism, or none.</summary>
    NotKerberos,

    /// <summary>Not a token at all: not base64, not DER, or a structure that isn't what it says.</summary>
    Malformed,
}

/// <summary>
/// Reads a Negotiate token before any handshake, so that while <see cref="WindowsSignInOptions.AllowNtlm"/> is off the
/// server never answers NTLM, wrapped in SPNEGO or not: its challenge names the server's host, domains and OS, and its
/// last leg checks a password against the account database (an oracle, and a lockout lever). Only the structure is read:
/// the GSS-API <c>InitialContextToken</c> (RFC 2743 3.1: <c>[APPLICATION 0]</c>, the mechanism's OID, its token), and for
/// SPNEGO (RFC 4178, OID <c>1.3.6.1.5.5.2</c>) <c>NegTokenInit [0]</c> with <c>mechTypes [0]</c> and
/// <c>mechToken [2]</c>, or <c>NegTokenResp [1]</c> with <c>responseToken [2]</c>. DER only: definite lengths that fit,
/// fields in order, nothing left over.
/// <para>
/// A browser's Kerberos sign-in takes one leg (SPNEGO with Kerberos preferred and the AP-REQ as its optimistic token; the
/// server's AP-REP, mutual authentication, goes the other way and needs no answer). A client <c>NegTokenResp</c> is only
/// Kerberos when it carries another AP-REQ: Windows' Kerberos retries once with one after a <c>KRB_AP_ERR_SKEW</c> error
/// (MS-KILE), which is let through; any other <c>NegTokenResp</c> is a later leg of another mechanism (NTLM's third).
/// </para>
/// </summary>
internal static class NegotiateToken
{
    /// <summary>The <c>Authorization</c> header's prefix the Negotiate handler reads (ignoring case), and the rest is the token.</summary>
    private const string Prefix = "Negotiate ";

    /// <summary>1.3.6.1.5.5.2: SPNEGO.</summary>
    private static ReadOnlySpan<byte> SpnegoOid => [0x2B, 0x06, 0x01, 0x05, 0x05, 0x02];

    /// <summary>1.2.840.113554.1.2.2: Kerberos V5.</summary>
    private static ReadOnlySpan<byte> KerberosOid => [0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02];

    /// <summary>1.2.840.48018.1.2.2: Kerberos V5 as Windows first lists it (an old misencoding of the same OID).</summary>
    private static ReadOnlySpan<byte> MsKerberosOid => [0x2A, 0x86, 0x48, 0x82, 0xF7, 0x12, 0x01, 0x02, 0x02];

    /// <summary>
    /// What the request's <c>Authorization</c> header offers, read as the Negotiate handler reads it (the same header value,
    /// <see cref="Prefix"/> ignoring case, the rest trimmed and base64-decoded, whitespace inside ignored); null when the
    /// handler wouldn't read it (no header, another scheme): there is no handshake to run then. <c>NTLM</c> as the
    /// scheme is <see cref="NegotiateTokenKind.NotKerberos"/>.
    /// </summary>
    public static NegotiateTokenKind? Inspect(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.Equals("NTLM", StringComparison.OrdinalIgnoreCase) || header.StartsWith("NTLM ", StringComparison.OrdinalIgnoreCase))
        {
            return NegotiateTokenKind.NotKerberos;
        }

        if (!header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        byte[] token;
        try
        {
            token = Convert.FromBase64String(header[Prefix.Length..].Trim());
        }
        catch (FormatException)
        {
            return NegotiateTokenKind.Malformed;
        }

        return Classify(token);
    }

    /// <summary>What a decoded Negotiate token offers (see <see cref="NegotiateTokenKind"/>).</summary>
    public static NegotiateTokenKind Classify(ReadOnlySpan<byte> token)
    {
        // Whatever the framing, an NTLM message starts with its signature: never let one through.
        if (token.IndexOf("NTLMSSP\0"u8) >= 0)
        {
            return NegotiateTokenKind.NotKerberos;
        }

        if (!Der.TryReadOnly(token, out var tag, out var content))
        {
            return NegotiateTokenKind.Malformed;
        }

        return tag switch
        {
            // A client's later leg: SPNEGO's NegTokenResp, on its own.
            0xA1 => ClassifyResponse(content),
            0x60 => ClassifyInitial(content),
            _ => NegotiateTokenKind.Malformed,
        };
    }

    /// <summary>The content of a GSS-API <c>InitialContextToken</c>: the mechanism's OID, then its token.</summary>
    private static NegotiateTokenKind ClassifyInitial(ReadOnlySpan<byte> content)
    {
        if (!Der.TryRead(ref content, out var tag, out var oid) || tag != 0x06)
        {
            return NegotiateTokenKind.Malformed;
        }

        if (IsKerberos(oid))
        {
            return IsApReq(content) ? NegotiateTokenKind.Kerberos : NegotiateTokenKind.NotKerberos;
        }

        if (!oid.SequenceEqual(SpnegoOid))
        {
            return NegotiateTokenKind.NotKerberos;
        }

        // NegotiationToken ::= CHOICE { negTokenInit [0], negTokenResp [1] }: an initial token is the former.
        if (!Der.TryReadOnly(content, out tag, out var choice) || tag != 0xA0
            || !Der.TryReadOnly(choice, out tag, out var init) || tag != 0x30)
        {
            return NegotiateTokenKind.Malformed;
        }

        // NegTokenInit ::= SEQUENCE { mechTypes [0], reqFlags [1] OPTIONAL, mechToken [2] OPTIONAL, mechListMIC [3] OPTIONAL }
        if (!TryReadFields(init, out var fields) || fields[0] is not { } mechTypesField)
        {
            return NegotiateTokenKind.Malformed;
        }

        if (!Der.TryReadOnly(mechTypesField.Span, out tag, out var mechTypes) || tag != 0x30)
        {
            return NegotiateTokenKind.Malformed;
        }

        var first = true;
        var preferred = false;
        while (!mechTypes.IsEmpty)
        {
            if (!Der.TryRead(ref mechTypes, out tag, out var mech) || tag != 0x06 || mech.IsEmpty)
            {
                return NegotiateTokenKind.Malformed;
            }

            preferred |= first && IsKerberos(mech);
            first = false;
        }

        if (first)
        {
            return NegotiateTokenKind.Malformed;
        }

        return preferred && OctetString(fields[2]) is { } mechToken && IsGssApReq(mechToken.Span)
            ? NegotiateTokenKind.Kerberos
            : NegotiateTokenKind.NotKerberos;
    }

    /// <summary>
    /// The content of a <c>NegTokenResp</c>: Kerberos only when its <c>responseToken</c> is an AP-REQ (a retry after a
    /// clock skew error), else a later leg of another mechanism.
    /// </summary>
    private static NegotiateTokenKind ClassifyResponse(ReadOnlySpan<byte> content)
    {
        // NegTokenResp ::= SEQUENCE { negState [0], supportedMech [1], responseToken [2], mechListMIC [3]: all OPTIONAL }
        if (!Der.TryReadOnly(content, out var tag, out var response) || tag != 0x30 || !TryReadFields(response, out var fields))
        {
            return NegotiateTokenKind.Malformed;
        }

        return OctetString(fields[2]) is { } token && IsGssApReq(token.Span) ? NegotiateTokenKind.Kerberos : NegotiateTokenKind.NotKerberos;
    }

    /// <summary>
    /// The contents of the context-tagged fields <c>[0]</c> to <c>[3]</c> of a SEQUENCE, each at most once and in order
    /// (DER); false for any other tag.
    /// </summary>
    private static bool TryReadFields(ReadOnlySpan<byte> sequence, out ReadOnlyMemory<byte>?[] fields)
    {
        fields = new ReadOnlyMemory<byte>?[4];
        var next = 0;
        while (!sequence.IsEmpty)
        {
            if (!Der.TryRead(ref sequence, out var tag, out var field) || tag < 0xA0 || tag > 0xA3 || tag - 0xA0 < next)
            {
                return false;
            }

            next = tag - 0xA0 + 1;
            fields[tag - 0xA0] = field.ToArray();
        }

        return true;
    }

    /// <summary>The bytes of an explicitly tagged OCTET STRING field, or null when absent or not one.</summary>
    private static ReadOnlyMemory<byte>? OctetString(ReadOnlyMemory<byte>? field) =>
        field is { } f && Der.TryReadOnly(f.Span, out var tag, out var bytes) && tag == 0x04 ? bytes.ToArray() : null;

    /// <summary>A Kerberos mechanism's GSS-API token holding an AP-REQ: <c>[APPLICATION 0]</c>, a Kerberos OID, then <see cref="IsApReq"/>.</summary>
    private static bool IsGssApReq(ReadOnlySpan<byte> token) =>
        Der.TryReadOnly(token, out var tag, out var content) && tag == 0x60
        && Der.TryRead(ref content, out tag, out var oid) && tag == 0x06 && IsKerberos(oid)
        && IsApReq(content);

    /// <summary>A Kerberos token ID of AP-REQ (<c>01 00</c>, RFC 4121 4.1) then the AP-REQ itself, <c>[APPLICATION 14]</c>.</summary>
    private static bool IsApReq(ReadOnlySpan<byte> token) =>
        token is [0x01, 0x00, ..] && Der.TryReadOnly(token[2..], out var tag, out var apReq) && tag == 0x6E && !apReq.IsEmpty;

    private static bool IsKerberos(ReadOnlySpan<byte> oid) => oid.SequenceEqual(KerberosOid) || oid.SequenceEqual(MsKerberosOid);

    /// <summary>The little DER (X.690) reading the checks need: one-byte tags, definite lengths of up to four bytes.</summary>
    private static class Der
    {
        /// <summary>Reads one element off the front of <paramref name="data"/>, which moves past it.</summary>
        public static bool TryRead(scoped ref ReadOnlySpan<byte> data, out byte tag, out ReadOnlySpan<byte> content)
        {
            content = default;
            tag = 0;
            if (data.Length < 2 || (data[0] & 0x1F) == 0x1F)
            {
                // Too short, or a tag number that takes more bytes: none of the tags read here does.
                return false;
            }

            tag = data[0];
            int length = data[1];
            var header = 2;
            if (length >= 0x80)
            {
                // 0x80 is an indefinite length, which DER doesn't have; more than four bytes is no token's.
                var count = length & 0x7F;
                if (count is 0 or > 4 || data.Length < 2 + count || data[2] == 0)
                {
                    return false;
                }

                long value = 0;
                for (var i = 0; i < count; i++)
                {
                    value = (value << 8) | data[2 + i];
                }

                if (value < 0x80 || value > int.MaxValue)
                {
                    return false;
                }

                length = (int)value;
                header = 2 + count;
            }

            if (data.Length - header < length)
            {
                return false;
            }

            content = data.Slice(header, length);
            data = data[(header + length)..];
            return true;
        }

        /// <summary>Reads the one element <paramref name="data"/> holds, with nothing after it.</summary>
        public static bool TryReadOnly(ReadOnlySpan<byte> data, out byte tag, out ReadOnlySpan<byte> content) =>
            TryRead(ref data, out tag, out content) && data.IsEmpty;
    }
}
