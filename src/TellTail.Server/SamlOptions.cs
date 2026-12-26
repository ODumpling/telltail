using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// SAML 2.0 sign-in settings, the <c>Auth:Saml</c> configuration section. Turned on by setting
/// <see cref="IdpMetadataUrl"/> or <see cref="IdpSsoUrl"/>.
/// </summary>
public sealed class SamlOptions
{
    public const string SectionName = "Auth:Saml";

    /// <summary>NameID format of a different identifier at every sign-in, which can't be linked to a user.</summary>
    internal const string TransientNameIdFormat = "urn:oasis:names:tc:SAML:2.0:nameid-format:transient";

    /// <summary>NameID format saying nothing of the identifier.</summary>
    internal const string UnspecifiedNameIdFormat = "urn:oasis:names:tc:SAML:1.1:nameid-format:unspecified";

    /// <summary>
    /// HTTPS URL of the identity provider's SAML metadata: its entity ID, single sign-on URL and signing certificates,
    /// fetched at the first sign-in and again every <see cref="IdpMetadataRefreshInterval"/>.
    /// </summary>
    public string? IdpMetadataUrl { get; set; }

    /// <summary>How long fetched metadata is used before it is fetched again (a failed fetch keeps the last one).</summary>
    public TimeSpan IdpMetadataRefreshInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The identity provider's entity ID (its <c>Issuer</c>); required without metadata, checked against it with, and
    /// required to pick the identity provider's entry when the metadata is an <c>EntitiesDescriptor</c> aggregate.
    /// </summary>
    public string? IdpEntityId { get; set; }

    /// <summary>Without metadata: the identity provider's single sign-on URL for the HTTP-Redirect binding.</summary>
    public string? IdpSsoUrl { get; set; }

    /// <summary>
    /// The identity provider's signing certificate(s), PEM (several for a rollover) or base64 DER. Required without
    /// metadata; with it, these are trusted instead of the metadata's.
    /// </summary>
    public string? IdpCertificate { get; set; }

    /// <summary>File holding <see cref="IdpCertificate"/> (PEM or DER), relative to the content root.</summary>
    public string? IdpCertificateFile { get; set; }

    /// <summary>TellTail's public URL as browsers reach it, such as <c>https://telltail.example.com</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>TellTail's entity ID at the identity provider. Default: the metadata URL, <c>{BaseUrl}/api/auth/saml/metadata</c>.</summary>
    public string? EntityId { get; set; }

    /// <summary>Shown on the login page as "Sign in with ...".</summary>
    public string DisplayName { get; set; } = "SAML single sign-on";

    /// <summary>
    /// NameID format asked for, and the only one accepted. Empty: none asked for, and any accepted (the identity
    /// provider's choice). Transient NameIDs are always refused.
    /// </summary>
    public string NameIdFormat { get; set; } = "urn:oasis:names:tc:SAML:2.0:nameid-format:persistent";

    /// <summary>
    /// Also accept a NameID with no format, or the unspecified one, when <see cref="NameIdFormat"/> is set: only for an
    /// identity provider that sends its persistent identifier so.
    /// </summary>
    public bool AllowUnspecifiedNameIdFormat { get; set; }

    /// <summary>
    /// Attribute naming new users (unset: their email, else the NameID) and, with <see cref="LinkLocalUsers"/>, matched to
    /// local user names (unset: the NameID).
    /// </summary>
    public string? UserNameAttribute { get; set; }

    /// <summary>Attribute giving a new user's email.</summary>
    public string? EmailAttribute { get; set; } = "email";

    /// <summary>Attribute holding the user's groups or roles, matched against <see cref="Roles"/>.</summary>
    public string RoleAttribute { get; set; } = "groups";

    /// <summary>
    /// Role → attribute values granting it, e.g. <c>Admin: ["telltail-admins"]</c>. When set, the identity provider owns
    /// the role of users who sign in with it: every sign-in applies the highest matching role, or
    /// <see cref="DefaultRole"/> (except demoting the last enabled Admin).
    /// </summary>
    public Dictionary<string, string[]> Roles { get; set; } = [];

    /// <summary>Create unknown users on their first sign-in. Off: only users already linked (or linkable) sign in.</summary>
    public bool AutoProvision { get; set; }

    /// <summary>
    /// Link a local user (one without single sign-on or LDAP, and not an Admin) whose user name equals the assertion's
    /// user name (<see cref="UserNameAttribute"/>'s only value, else the NameID) exactly, ignoring ASCII case, the first
    /// time it signs in. Off: such a sign-in creates a new user (with <see cref="AutoProvision"/>) or is refused.
    /// </summary>
    public bool LinkLocalUsers { get; set; }

    /// <summary>Role for new users, and for users whose attribute matches none of <see cref="Roles"/>; <c>none</c> refuses them (needs <see cref="Roles"/>).</summary>
    public string? DefaultRole { get; set; } = Role.Viewer;

    /// <summary>Clock difference allowed with the identity provider when checking an assertion's validity period (at most 10 minutes).</summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Accept SHA-1 signatures and digests, which can be forged with enough effort. Only for an identity provider that can't use SHA-256.</summary>
    public bool AllowSha1 { get; set; }

    /// <summary>
    /// PFX file (relative to the content root) with TellTail's own certificate and RSA private key: decrypts encrypted
    /// assertions and, with <see cref="SignAuthnRequests"/>, signs sign-in requests. Published in the metadata.
    /// </summary>
    public string? CertificateFile { get; set; }

    /// <summary>Password of <see cref="CertificateFile"/>; prefer an environment variable.</summary>
    public string? CertificatePassword { get; set; }

    /// <summary>Sign sign-in requests (AuthnRequests) with <see cref="CertificateFile"/>.</summary>
    public bool SignAuthnRequests { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(IdpMetadataUrl) || !string.IsNullOrWhiteSpace(IdpSsoUrl);

    /// <summary><see cref="IdpMetadataUrl"/>, checked at startup.</summary>
    internal Uri? IdpMetadataUri { get; set; }

    /// <summary><see cref="IdpSsoUrl"/>, checked at startup.</summary>
    internal Uri? IdpSsoUri { get; set; }

    /// <summary>The identity provider certificates from <see cref="IdpCertificate"/> or <see cref="IdpCertificateFile"/>; empty: the metadata's.</summary>
    internal IReadOnlyList<X509Certificate2> IdpCertificates { get; set; } = [];

    /// <summary>Where the identity provider posts its responses: <c>{BaseUrl}/api/auth/saml/acs</c>.</summary>
    internal string AcsUrl { get; set; } = "";

    /// <summary>TellTail's metadata: <c>{BaseUrl}/api/auth/saml/metadata</c>.</summary>
    internal string MetadataUrl { get; set; } = "";

    /// <summary><see cref="CertificateFile"/>, loaded at startup.</summary>
    internal X509Certificate2? Certificate { get; set; }

    /// <summary>Where these settings are read from, as messages name them: <see cref="SectionName"/>, or the console's own.</summary>
    internal string Section { get; init; } = SectionName;

    /// <summary>
    /// What the sign-in's state and tickets are protected for, after the protectors' own purposes: none for a tenant's, so
    /// a sign-in under way across an upgrade still completes; the console's own for its single sign-on.
    /// </summary>
    internal string[] Purposes { get; init; } = [];

    /// <summary>
    /// Checks the settings, failing startup with what to fix, and fills in the derived values: the service provider's
    /// endpoints are under <paramref name="basePath"/> (the console's single sign-on has its own).
    /// </summary>
    internal static void Validate(SamlOptions options, string contentRoot, string basePath = SamlAuthentication.BasePath)
    {
        var section = options.Section;
        if (!string.IsNullOrWhiteSpace(options.IdpMetadataUrl) && !string.IsNullOrWhiteSpace(options.IdpSsoUrl))
        {
            throw new InvalidOperationException($"Set {section}:IdpMetadataUrl or {section}:IdpSsoUrl (with IdpEntityId and IdpCertificate), not both.");
        }

        if (!string.IsNullOrWhiteSpace(options.IdpMetadataUrl))
        {
            if (!Uri.TryCreate(options.IdpMetadataUrl.Trim(), UriKind.Absolute, out var metadata) || metadata.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException($"{section}:IdpMetadataUrl must be an https:// URL, not '{options.IdpMetadataUrl}'.");
            }

            options.IdpMetadataUri = metadata;
            if (options.IdpMetadataRefreshInterval < TimeSpan.FromMinutes(1))
            {
                throw new InvalidOperationException($"{section}:IdpMetadataRefreshInterval must be at least 1 minute.");
            }
        }
        else
        {
            if (!Uri.TryCreate(options.IdpSsoUrl!.Trim(), UriKind.Absolute, out var sso) || sso.Scheme is not ("https" or "http"))
            {
                throw new InvalidOperationException($"{section}:IdpSsoUrl must be an https:// (or http://) URL, not '{options.IdpSsoUrl}'.");
            }

            options.IdpSsoUri = sso;
            if (string.IsNullOrWhiteSpace(options.IdpEntityId))
            {
                throw new InvalidOperationException($"{section}:IdpEntityId is required with {section}:IdpSsoUrl.");
            }

            if (string.IsNullOrWhiteSpace(options.IdpCertificate) && string.IsNullOrWhiteSpace(options.IdpCertificateFile))
            {
                throw new InvalidOperationException($"{section}:IdpCertificate or {section}:IdpCertificateFile is required with {section}:IdpSsoUrl.");
            }
        }

        options.IdpEntityId = string.IsNullOrWhiteSpace(options.IdpEntityId) ? null : options.IdpEntityId.Trim();
        options.IdpCertificates = ReadIdpCertificates(options, contentRoot);

        if (string.IsNullOrWhiteSpace(options.BaseUrl)
            || !Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("https" or "http")
            || !string.IsNullOrEmpty(baseUri.Query)
            || !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new InvalidOperationException(
                $"{section}:BaseUrl is required: TellTail's public URL as browsers reach it, such as https://telltail.example.com (not '{options.BaseUrl}').");
        }

        var root = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        options.AcsUrl = $"{root}{basePath}/acs";
        options.MetadataUrl = $"{root}{basePath}/metadata";
        options.EntityId = string.IsNullOrWhiteSpace(options.EntityId) ? options.MetadataUrl : options.EntityId.Trim();

        options.NameIdFormat = options.NameIdFormat?.Trim() ?? "";
        if (options.NameIdFormat == TransientNameIdFormat)
        {
            throw new InvalidOperationException($"{section}:NameIdFormat can't be transient: a transient NameID changes at every sign-in. Use persistent.");
        }

        if (options.NameIdFormat.Length > 0 && !Uri.TryCreate(options.NameIdFormat, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{section}:NameIdFormat must be a URI such as urn:oasis:names:tc:SAML:2.0:nameid-format:persistent.");
        }

        if (string.IsNullOrWhiteSpace(options.RoleAttribute))
        {
            throw new InvalidOperationException($"{section}:RoleAttribute is required.");
        }

        if (options.ClockSkew < TimeSpan.Zero || options.ClockSkew > TimeSpan.FromMinutes(10))
        {
            throw new InvalidOperationException($"{section}:ClockSkew must be between 0 and 10 minutes.");
        }

        if (!string.IsNullOrWhiteSpace(options.CertificateFile))
        {
            var path = Path.GetFullPath(options.CertificateFile, contentRoot);
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"{section}:CertificateFile {path} doesn't exist.");
            }

            X509Certificate2 certificate;
            try
            {
                certificate = X509CertificateLoader.LoadPkcs12FromFile(path, options.CertificatePassword, X509KeyStorageFlags.EphemeralKeySet);
            }
            catch (CryptographicException e)
            {
                throw new InvalidOperationException($"{section}:CertificateFile {path} can't be read (a PFX file; is {section}:CertificatePassword right?): {e.Message}", e);
            }

            using (var key = certificate.GetRSAPrivateKey())
            {
                if (key is null)
                {
                    throw new InvalidOperationException($"{section}:CertificateFile {path} must hold an RSA certificate with its private key.");
                }
            }

            options.Certificate = certificate;
        }
        else if (options.SignAuthnRequests)
        {
            throw new InvalidOperationException($"{section}:SignAuthnRequests needs {section}:CertificateFile, the key that signs them.");
        }

        ExternalSignIn.ValidateRoles(section, options.Roles);
        if (string.IsNullOrWhiteSpace(options.DefaultRole) || string.Equals(options.DefaultRole.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            if (options.Roles.Count == 0)
            {
                throw new InvalidOperationException($"{section}:DefaultRole none refuses users no attribute value maps to a role: set {section}:Roles too.");
            }

            options.DefaultRole = null;
        }
        else
        {
            options.DefaultRole = Role.Normalize(options.DefaultRole.Trim())
                ?? throw new InvalidOperationException($"{section}:DefaultRole must be one of {string.Join(", ", Role.All)} or none.");
        }
    }

    private static List<X509Certificate2> ReadIdpCertificates(SamlOptions options, string contentRoot)
    {
        var section = options.Section;
        if (!string.IsNullOrWhiteSpace(options.IdpCertificate) && !string.IsNullOrWhiteSpace(options.IdpCertificateFile))
        {
            throw new InvalidOperationException($"Set {section}:IdpCertificate or {section}:IdpCertificateFile, not both.");
        }

        string setting;
        byte[] content;
        if (!string.IsNullOrWhiteSpace(options.IdpCertificateFile))
        {
            var path = Path.GetFullPath(options.IdpCertificateFile, contentRoot);
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"{section}:IdpCertificateFile {path} doesn't exist.");
            }

            setting = $"{section}:IdpCertificateFile {path}";
            content = File.ReadAllBytes(path);
        }
        else if (!string.IsNullOrWhiteSpace(options.IdpCertificate))
        {
            setting = $"{section}:IdpCertificate";
            content = System.Text.Encoding.UTF8.GetBytes(options.IdpCertificate.Trim());
        }
        else
        {
            return [];
        }

        List<X509Certificate2> certificates;
        try
        {
            certificates = ParseCertificates(content);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            throw new InvalidOperationException($"{setting} isn't a certificate (PEM or DER): {e.Message}", e);
        }

        if (certificates.Count == 0)
        {
            throw new InvalidOperationException($"{setting} holds no certificate.");
        }

        foreach (var certificate in certificates)
        {
            using var rsa = certificate.GetRSAPublicKey();
            using var ecdsa = certificate.GetECDsaPublicKey();
            if (rsa is null && ecdsa is null)
            {
                throw new InvalidOperationException($"{setting}: certificate {certificate.Subject} has neither an RSA nor an ECDSA key.");
            }
        }

        return certificates;
    }

    /// <summary>Every certificate of PEM text, or the one of DER bytes (raw or base64).</summary>
    internal static List<X509Certificate2> ParseCertificates(byte[] content)
    {
        var text = System.Text.Encoding.UTF8.GetString(content);
        if (text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            var collection = new X509Certificate2Collection();
            collection.ImportFromPem(text);
            return [.. collection];
        }

        var der = content;
        var trimmed = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (trimmed.Length > 0 && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))
        {
            der = Convert.FromBase64String(trimmed);
        }

        return [X509CertificateLoader.LoadCertificate(der)];
    }
}
