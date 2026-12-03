using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace TellTail.Data.ApiKeys;

/// <summary>Generates API key tokens and the hashes stored in their place.</summary>
public static class ApiKeyTokens
{
    private const string Prefix = "tt_";
    private const int DisplayPrefixLength = 10;

    /// <summary>A new random token: <c>tt_</c> + 32 random bytes, base64url.</summary>
    public static string Generate() => Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// Tokens carry 256 random bits, so a fast unsalted hash is enough to make a leaked database useless
    /// while still allowing lookup by hash.
    /// </summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string DisplayPrefix(string token) => token[..Math.Min(DisplayPrefixLength, token.Length)];
}
