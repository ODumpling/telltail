using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Sign-in cookie keys in <c>&lt;data&gt;/keys</c>: encrypted with <c>DataProtection:CertificatePath</c>, else a private folder.</summary>
public sealed class KeyProtectionTests : IDisposable
{
    private const string Password = "pfx password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;

    private string KeysFolder => Path.Combine(_dataPath, "keys");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public async Task Keys_are_encrypted_with_the_configured_certificate_and_survive_a_restart()
    {
        var settings = CertificateSettings();
        string cookie;
        await using (var server = TellTailFactory.WithDataPath(_dataPath, settings))
        {
            cookie = await server.SignInCookieAsync(Role.Viewer);
        }

        var key = File.ReadAllText(Assert.Single(Directory.GetFiles(KeysFolder, "*.xml")));
        Assert.Contains("<EncryptedData", key, StringComparison.Ordinal);
        Assert.DoesNotContain("<value>", key, StringComparison.Ordinal);

        SqliteConnection.ClearAllPools();
        await using (var server = TellTailFactory.WithDataPath(_dataPath, settings))
        {
            Assert.Equal("viewer", await SignedInUserAsync(server, cookie));
        }
    }

    [Fact]
    public async Task Keys_written_before_a_certificate_was_configured_stay_readable()
    {
        string cookie;
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            cookie = await server.SignInCookieAsync(Role.Viewer);
        }

        Assert.Contains("<value>", File.ReadAllText(Assert.Single(Directory.GetFiles(KeysFolder, "*.xml"))), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(KeysFolder));
        }

        SqliteConnection.ClearAllPools();
        await using (var server = TellTailFactory.WithDataPath(_dataPath, CertificateSettings()))
        {
            Assert.Equal("viewer", await SignedInUserAsync(server, cookie));
        }
    }

    private Dictionary<string, string> CertificateSettings()
    {
        var path = Path.Combine(_dataPath, "keys.pfx");
        if (!File.Exists(path))
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=TellTail keys", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, Password));
        }

        return new Dictionary<string, string> { ["DataProtection:CertificatePath"] = path, ["DataProtection:CertificatePassword"] = Password };
    }

    private static async Task<string?> SignedInUserAsync(TellTailFactory server, string cookie)
    {
        var client = server.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        var state = await client.GetFromJsonAsync<AuthState>("/api/auth/state", Ct);
        return state!.User?.UserName;
    }

    private sealed record AuthState(AuthUser? User);

    private sealed record AuthUser(string UserName);
}
