using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace TellTail.Server;

/// <summary><c>DataProtection:*</c> (read at startup): encrypting the sign-in cookie keys at rest.</summary>
public sealed class KeyProtectionOptions
{
    public const string SectionName = "DataProtection";

    /// <summary>PFX file (relative to the content root) whose certificate encrypts new keys; it must hold the private key.</summary>
    public string? CertificatePath { get; set; }

    public string? CertificatePassword { get; set; }
}

/// <summary>
/// Encrypts new sign-in cookie keys: with <see cref="KeyProtectionOptions.CertificatePath"/> when set, else with DPAPI
/// on Windows (one node: keys in the data folder). Otherwise they are stored as is, with a startup warning. Keys
/// written before stay readable either way.
/// </summary>
internal static class KeyProtection
{
    private sealed record Status(bool Encrypted, bool InDataFolder);

    public static IDataProtectionBuilder ProtectKeys(this IDataProtectionBuilder dataProtection, IHostApplicationBuilder builder, bool cluster)
    {
        var options = builder.Configuration.GetSection(KeyProtectionOptions.SectionName).Get<KeyProtectionOptions>() ?? new();
        var encrypted = true;
        if (!string.IsNullOrWhiteSpace(options.CertificatePath))
        {
            var path = Path.Combine(builder.Environment.ContentRootPath, options.CertificatePath);
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, options.CertificatePassword);
            if (!certificate.HasPrivateKey)
            {
                throw new InvalidOperationException($"DataProtection:CertificatePath ({path}) has no private key; keys couldn't be decrypted.");
            }

            dataProtection.ProtectKeysWithCertificate(certificate);
        }
        else if (OperatingSystem.IsWindows() && !cluster)
        {
            dataProtection.ProtectKeysWithDpapi();
        }
        else
        {
            encrypted = false;
        }

        builder.Services.AddSingleton(new Status(encrypted, InDataFolder: !cluster));
        return dataProtection;
    }

    /// <summary>Keeps the keys folder private to this user (not Windows: install ACLs do that) and warns about unencrypted keys.</summary>
    public static WebApplication SecureKeyStorage(this WebApplication app)
    {
        var status = app.Services.GetRequiredService<Status>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(KeyProtection));
        var folder = Path.Combine(EventStorage.ResolveDataPath(app.Services), "keys");
        if (status.InDataFolder && !OperatingSystem.IsWindows())
        {
            try
            {
                Directory.CreateDirectory(folder);
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Couldn't make the sign-in keys folder {Folder} private to this user", folder);
            }
        }

        if (!status.Encrypted)
        {
            logger.LogWarning(
                "Sign-in cookie keys in {Location} aren't encrypted at rest: set DataProtection:CertificatePath to a PFX file{Scope} to encrypt new keys",
                status.InDataFolder ? folder : "the metadata database",
                status.InDataFolder ? "" : " (the same on every node)");
        }

        return app;
    }
}
