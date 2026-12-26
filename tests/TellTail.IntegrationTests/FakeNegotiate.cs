using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// A Windows account a test signs in as: what the Negotiate handshake would have authenticated. <see cref="Protocol"/>
/// is the identity's authentication type, as the real handler sets it (<c>Kerberos</c> or <c>NTLM</c>); <see cref="Sid"/>
/// and <see cref="Groups"/> (group SIDs) are what a Windows token carries (none off Windows).
/// </summary>
internal sealed record FakeWindowsAccount(string Name, string? Sid = null, string[]? Groups = null, string Protocol = "Kerberos")
{
    /// <summary>
    /// The <c>Authorization</c> header carrying this account to <see cref="FakeNegotiateHandler"/>: shaped as a Kerberos
    /// AP-REQ (the account, as JSON, in its place), so it gets past the check that keeps anything but Kerberos from the
    /// handshake while NTLM isn't allowed.
    /// </summary>
    public AuthenticationHeaderValue Header() =>
        new("Negotiate", Convert.ToBase64String(GssTokens.Kerberos(JsonSerializer.SerializeToUtf8Bytes(this))));
}

/// <summary>Hand-built Negotiate tokens: GSS-API, Kerberos, SPNEGO and NTLM framing (DER), for tests.</summary>
internal static class GssTokens
{
    public static readonly byte[] SpnegoOid = [0x2B, 0x06, 0x01, 0x05, 0x05, 0x02];
    public static readonly byte[] KerberosOid = [0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02];
    public static readonly byte[] MsKerberosOid = [0x2A, 0x86, 0x48, 0x82, 0xF7, 0x12, 0x01, 0x02, 0x02];
    public static readonly byte[] NtlmOid = [0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A];

    /// <summary>NTLM's first message (NEGOTIATE): Unicode, NTLM, always sign, extended session security; no names.</summary>
    public static readonly byte[] NtlmNegotiate = [.. "NTLMSSP\0"u8, 1, 0, 0, 0, 0x05, 0x82, 0x08, 0x00, .. new byte[16]];

    /// <summary>The start of NTLM's third message (AUTHENTICATE).</summary>
    public static readonly byte[] NtlmAuthenticate = [.. "NTLMSSP\0"u8, 3, 0, 0, 0, .. new byte[56]];

    /// <summary>A DER element: <paramref name="tag"/>, its length, <paramref name="content"/>.</summary>
    public static byte[] Der(byte tag, params byte[] content)
    {
        var length = content.Length;
        byte[] lengthBytes = length < 0x80 ? [(byte)length]
            : length < 0x100 ? [0x81, (byte)length]
            : length < 0x10000 ? [0x82, (byte)(length >> 8), (byte)length]
            : [0x83, (byte)(length >> 16), (byte)(length >> 8), (byte)length];
        return [tag, .. lengthBytes, .. content];
    }

    /// <summary>A GSS-API Kerberos token with an AP-REQ (<c>[APPLICATION 14]</c>) holding <paramref name="body"/>.</summary>
    public static byte[] Kerberos(byte[] body, byte[]? oid = null) => Der(0x60, [.. Der(0x06, oid ?? KerberosOid), 0x01, 0x00, .. Der(0x6E, body)]);

    /// <summary>A SPNEGO <c>NegTokenInit</c> listing <paramref name="mechs"/>, with <paramref name="mechToken"/> if given.</summary>
    public static byte[] NegTokenInit(byte[][] mechs, byte[]? mechToken)
    {
        byte[] fields = [.. Der(0xA0, Der(0x30, [.. mechs.SelectMany(m => Der(0x06, m))])), .. mechToken is null ? [] : Der(0xA2, Der(0x04, mechToken))];
        return Der(0x60, [.. Der(0x06, SpnegoOid), .. Der(0xA0, Der(0x30, fields))]);
    }

    /// <summary>A SPNEGO <c>NegTokenResp</c> (accept-incomplete), with <paramref name="responseToken"/> if given.</summary>
    public static byte[] NegTokenResp(byte[]? responseToken) =>
        Der(0xA1, Der(0x30, [.. Der(0xA0, Der(0x0A, 1)), .. responseToken is null ? [] : Der(0xA2, Der(0x04, responseToken))]));

    /// <summary>The body of the AP-REQ <see cref="Kerberos"/> built, or null when <paramref name="token"/> isn't one.</summary>
    public static byte[]? KerberosBody(byte[] token)
    {
        var at = 0;
        if (!Read(token, ref at, 0x60, out var outer) || outer.end != token.Length)
        {
            return null;
        }

        at = outer.start;
        if (!Read(token, ref at, 0x06, out var oid) || at + 2 > token.Length || token[at] != 1 || token[at + 1] != 0)
        {
            return null;
        }

        at += 2;
        return Read(token, ref at, 0x6E, out var body) ? token[body.start..body.end] : null;
    }

    private static bool Read(byte[] data, ref int at, byte tag, out (int start, int end) content)
    {
        content = default;
        if (at + 2 > data.Length || data[at] != tag)
        {
            return false;
        }

        int length = data[at + 1], header = 2;
        if (length >= 0x80)
        {
            var count = length & 0x7F;
            length = 0;
            for (var i = 0; i < count; i++)
            {
                length = (length << 8) | data[at + 2 + i];
            }

            header += count;
        }

        content = (at + header, at + header + length);
        if (content.end > data.Length)
        {
            return false;
        }

        at = content.end;
        return true;
    }
}

/// <summary>
/// Stands in for the Negotiate handler (real Kerberos can't run in tests): <c>Authorization: Negotiate</c> carrying a
/// <see cref="FakeWindowsAccount"/> authenticates as it, with the claims a <c>WindowsIdentity</c> has (primary SID, group
/// SIDs); any other token fails, as a bad handshake would. Without the header, there's no result (the endpoint challenges).
/// </summary>
internal sealed class FakeNegotiateHandler(IOptionsMonitor<NegotiateOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<NegotiateOptions>(options, logger, encoder)
{
    /// <summary>Replaces the Windows sign-in scheme's handler with this one.</summary>
    public static void Use(IServiceCollection services) =>
        services.Configure<AuthenticationOptions>(o => o.SchemeMap[WindowsAuthentication.Scheme].HandlerType = typeof(FakeNegotiateHandler));

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Negotiate ", StringComparison.Ordinal))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        FakeWindowsAccount? account;
        try
        {
            var body = GssTokens.KerberosBody(Convert.FromBase64String(header["Negotiate ".Length..].Trim()));
            account = body is null ? null : JsonSerializer.Deserialize<FakeWindowsAccount>(Encoding.UTF8.GetString(body));
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            account = null;
        }

        if (account is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("bad token"));
        }

        var identity = new ClaimsIdentity(account.Protocol);
        identity.AddClaim(new Claim(identity.NameClaimType, account.Name));
        if (account.Sid is not null)
        {
            identity.AddClaim(new Claim(ClaimTypes.PrimarySid, account.Sid));
        }

        foreach (var group in account.Groups ?? [])
        {
            identity.AddClaim(new Claim(ClaimTypes.GroupSid, group));
        }

        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary><c>DOMAIN\Group</c> name → SID, as a domain controller would look them up (any case).</summary>
internal sealed class FakeWindowsGroupLookup : IWindowsGroupLookup
{
    public ConcurrentDictionary<string, string> Sids { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every lookup fails, as one with no domain controller to ask would.</summary>
    public bool Fail { get; set; }

    public int Calls;

    /// <summary>False: as off Windows, where nothing can be looked up.</summary>
    public bool Available { get; set; } = true;

    /// <summary>When set, each lookup waits for it first, as one asking a slow domain controller would.</summary>
    public ManualResetEventSlim? Gate { get; set; }

    public string? FindSid(string name)
    {
        Interlocked.Increment(ref Calls);
        Gate?.Wait(TimeSpan.FromSeconds(30));
        if (Fail)
        {
            throw new SystemException("The trust relationship between this workstation and the primary domain failed.");
        }

        return Sids.TryGetValue(name, out var sid) ? sid : null;
    }

    /// <summary>Names of accounts that aren't groups (users, computers).</summary>
    public ConcurrentDictionary<string, bool> NotGroups { get; } = new(StringComparer.OrdinalIgnoreCase);

    public WindowsAccountSid? FindAccount(string name) => FindSid(name) is { } sid ? new WindowsAccountSid(sid, !NotGroups.ContainsKey(name)) : null;
}

/// <summary>The system clock, moved on by <see cref="Advance"/> (its timers still run in real time).</summary>
internal sealed class ShiftedTime : TimeProvider
{
    private long _offsetTicks;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
}
