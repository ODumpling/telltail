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
    /// <summary>The <c>Authorization</c> header carrying this account to <see cref="FakeNegotiateHandler"/>.</summary>
    public AuthenticationHeaderValue Header() =>
        new("Negotiate", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this)));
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
            account = JsonSerializer.Deserialize<FakeWindowsAccount>(Encoding.UTF8.GetString(Convert.FromBase64String(header["Negotiate ".Length..])));
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return Task.FromResult(AuthenticateResult.Fail("bad token"));
        }

        var identity = new ClaimsIdentity(account!.Protocol);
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

/// <summary>Group SID → <c>DOMAIN\Group</c> names, as a domain controller would translate them.</summary>
internal sealed class FakeWindowsGroupNames : IWindowsGroupNames
{
    public ConcurrentDictionary<string, string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every lookup fails, as one with no domain controller to ask would.</summary>
    public bool Fail { get; set; }

    public int Calls;

    public IReadOnlyCollection<string> Translate(IReadOnlyCollection<string> sids)
    {
        Interlocked.Increment(ref Calls);
        if (Fail)
        {
            throw new SystemException("The trust relationship between this workstation and the primary domain failed.");
        }

        return [.. sids.Where(Names.ContainsKey).Select(s => Names[s])];
    }
}
