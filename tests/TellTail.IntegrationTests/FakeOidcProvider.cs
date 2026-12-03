using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace TellTail.IntegrationTests;

/// <summary>
/// In-process OIDC provider at <see cref="Issuer"/>, plugged in as the handler's backchannel: serves discovery, JWKS and
/// the token endpoint. The test plays the browser's part at the authorization endpoint by calling <see cref="IssueCode"/>
/// with the nonce and PKCE challenge from the authorize URL; the token endpoint checks the PKCE verifier.
/// </summary>
public sealed class FakeOidcProvider : HttpMessageHandler
{
    public const string Issuer = "https://idp.test";
    public const string ClientId = "telltail";
    public const string ClientSecret = "test-secret";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test-key" };
    private readonly ConcurrentDictionary<string, (Dictionary<string, object> Claims, string Challenge)> _codes = new();

    /// <summary>Registers an authorization code that yields an ID token with <paramref name="claims"/> and <paramref name="nonce"/>.</summary>
    public string IssueCode(Dictionary<string, object> claims, string nonce, string codeChallenge)
    {
        var code = Guid.NewGuid().ToString("N");
        _codes[code] = (new Dictionary<string, object>(claims) { ["nonce"] = nonce }, codeChallenge);
        return code;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/.well-known/openid-configuration":
                return Json(new Dictionary<string, object>
                {
                    ["issuer"] = Issuer,
                    ["authorization_endpoint"] = $"{Issuer}/authorize",
                    ["token_endpoint"] = $"{Issuer}/token",
                    ["jwks_uri"] = $"{Issuer}/jwks",
                    ["response_types_supported"] = new[] { "code" },
                    ["subject_types_supported"] = new[] { "public" },
                    ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
                    ["code_challenge_methods_supported"] = new[] { "S256" },
                });
            case "/jwks":
                var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(_key);
                return Json(new { keys = new[] { new { kty = jwk.Kty, kid = jwk.Kid, use = "sig", alg = "RS256", n = jwk.N, e = jwk.E } } });
            case "/token":
                var form = (await request.Content!.ReadAsStringAsync(cancellationToken))
                    .Split('&')
                    .Select(p => p.Split('=', 2))
                    .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
                if (!_codes.TryRemove(form["code"], out var grant)
                    || form.GetValueOrDefault("client_secret") != ClientSecret
                    || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))) != grant.Challenge)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "invalid_grant" }) };
                }

                var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = Issuer,
                    Audience = ClientId,
                    Claims = grant.Claims,
                    IssuedAt = DateTime.UtcNow,
                    Expires = DateTime.UtcNow.AddMinutes(5),
                    SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
                });
                return Json(new { access_token = "unused", token_type = "Bearer", id_token = idToken, expires_in = 300 });
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}
