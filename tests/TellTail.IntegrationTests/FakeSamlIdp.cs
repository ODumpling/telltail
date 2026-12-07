using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Web;
using System.Xml;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;
using ITfoxtec.Identity.Saml2.Schemas.Metadata;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Tokens.Saml2;

namespace TellTail.IntegrationTests;

/// <summary>
/// A SAML identity provider for the tests: a self-signed certificate made here, responses built and signed (or
/// encrypted) with the same library TellTail validates them with, and its metadata at <see cref="MetadataUrl"/> when
/// plugged in as the metadata client's handler. The test plays the browser: it reads the request ID from TellTail's
/// redirect (<see cref="ReadRequest"/>) and posts <see cref="Respond"/>'s response to the assertion consumer.
/// </summary>
public sealed class FakeSamlIdp : HttpMessageHandler
{
    public const string EntityId = "https://idp.test/saml";
    public const string SsoUrl = "https://idp.test/sso";
    public const string MetadataUrl = "https://idp.test/metadata";

    /// <summary>TellTail's addresses in the tests (the test server's base address).</summary>
    public const string BaseUrl = "http://localhost";
    public const string AcsUrl = $"{BaseUrl}/api/auth/saml/acs";
    public const string SpEntityId = $"{BaseUrl}/api/auth/saml/metadata";

    public const string Persistent = "urn:oasis:names:tc:SAML:2.0:nameid-format:persistent";
    public const string Transient = "urn:oasis:names:tc:SAML:2.0:nameid-format:transient";

    public const string Bearer = "urn:oasis:names:tc:SAML:2.0:cm:bearer";

    /// <summary>The identity provider's signing certificate, with its private key.</summary>
    public X509Certificate2 Certificate { get; } = CreateCertificate("idp.test");

    /// <summary>How many times the metadata was fetched (or tried while <see cref="MetadataDown"/>).</summary>
    public int MetadataFetches => _metadataFetches;

    /// <summary>The metadata endpoint answers 503.</summary>
    public bool MetadataDown { get; set; }

    /// <summary>The signing certificate the metadata publishes; default <see cref="Certificate"/>.</summary>
    public X509Certificate2? PublishedCertificate { get; set; }

    /// <summary>Changes the metadata as served (to wrap it in an aggregate, say).</summary>
    public Func<string, string>? ServeMetadata { get; set; }

    /// <summary>Runs before the metadata is served, with the request's token (to make it slow, say).</summary>
    public Func<CancellationToken, Task>? BeforeMetadata { get; set; }

    private int _metadataFetches;

    /// <summary><see cref="Certificate"/> as PEM (public only), for <c>Auth:Saml:IdpCertificate</c>.</summary>
    public string CertificatePem => Certificate.ExportCertificatePem();

    public static X509Certificate2 CreateCertificate(string name)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>The sign-in request TellTail redirected to (HTTP-Redirect binding): its XML, ID and query.</summary>
    public static (XmlDocument Xml, string Id, System.Collections.Specialized.NameValueCollection Query) ReadRequest(Uri location)
    {
        Assert.StartsWith(SsoUrl + "?", location.AbsoluteUri, StringComparison.Ordinal);
        var query = HttpUtility.ParseQueryString(location.Query);
        using var deflated = new DeflateStream(new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!)), CompressionMode.Decompress);
        using var reader = new StreamReader(deflated, Encoding.UTF8);
        var xml = new XmlDocument { XmlResolver = null };
        xml.LoadXml(reader.ReadToEnd());
        return (xml, xml.DocumentElement!.GetAttribute("ID"), query);
    }

    /// <summary>A response (its XML) for <paramref name="assertion"/>, signed as it says.</summary>
    public string Respond(Assertion assertion)
    {
        var config = new Saml2Configuration
        {
            Issuer = assertion.ResponseIssuer ?? assertion.Issuer,
            SigningCertificate = assertion.SignWith ?? Certificate,
            AuthnResponseSignType = assertion.Sign,
            SignatureAlgorithm = assertion.Sha1 ? Saml2SecurityAlgorithms.RsaSha1Signature : Saml2SecurityAlgorithms.RsaSha256Signature,
            EncryptionCertificate = assertion.EncryptFor,
        };
        config.EncryptionAlgorithm = assertion.DataEncryption ?? config.EncryptionAlgorithm;
        config.KeyEncryptionAlgorithm = assertion.KeyEncryption ?? config.KeyEncryptionAlgorithm;
        var response = new Saml2AuthnResponse(config)
        {
            InResponseTo = assertion.RequestId is null ? null : new Saml2Id(assertion.RequestId),
            Status = assertion.Status,
            Destination = assertion.Destination is null ? null : new Uri(assertion.Destination),
        };

        if (assertion.Status == Saml2StatusCodes.Success)
        {
            response.NameId = new Saml2NameIdentifier(assertion.NameId, assertion.NameIdFormat is null ? null : new Uri(assertion.NameIdFormat));
            var now = DateTime.UtcNow;
            var claims = assertion.Attributes.SelectMany(a => a.Value.Select(v => new Claim(a.Key, v))).ToList();
            var descriptor = new SecurityTokenDescriptor
            {
                // The token handler needs an attribute, so one the service provider ignores when there is none.
                Subject = new ClaimsIdentity(claims.Count > 0 ? claims : [new Claim("urn:test:unused", "1")]),
                Issuer = assertion.Issuer,
                Audience = assertion.Audience,
                IssuedAt = now + assertion.ValidFrom,
                NotBefore = now + assertion.ValidFrom,
                Expires = now + assertion.ValidFrom + assertion.ValidFor,
            };
            var confirmationData = new Saml2SubjectConfirmationData
            {
                Recipient = new Uri(assertion.Recipient),
                NotOnOrAfter = now + assertion.ValidFrom + assertion.ValidFor,
            };
            if ((assertion.ConfirmationInResponseTo ?? assertion.RequestId) is { } inResponseTo)
            {
                confirmationData.InResponseTo = new Saml2Id(inResponseTo);
            }

            var statement = new Saml2AuthenticationStatement(new Saml2AuthenticationContext(AuthnContextClassTypes.PasswordProtectedTransport))
            {
                AuthenticationInstant = now,
            };
            response.CreateSecurityToken(descriptor, statement, new Saml2SubjectConfirmation(new Uri(Bearer), confirmationData));
            var confirmations = response.Saml2SecurityToken.Assertion.Subject.SubjectConfirmations;
            var valid = confirmations.ToList();
            confirmations.Clear();
            foreach (var confirmation in assertion.ConfirmationsBefore.Concat(valid))
            {
                confirmations.Add(confirmation);
            }
        }

        var xml = new Saml2PostBinding().Bind(response).XmlDocument.OuterXml;

        // The library always signs; an unsigned response is a signed one with its signatures removed.
        return assertion.Unsigned
            ? Tamper(xml, (document, ns) =>
            {
                foreach (var signature in document.SelectNodes("//ds:Signature", ns)!.Cast<XmlNode>().ToList())
                {
                    signature.ParentNode!.RemoveChild(signature);
                }
            })
            : xml;
    }

    /// <summary>The form value of a response: base64 UTF-8.</summary>
    public static string Encode(string xml) => Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));

    /// <summary>Loads <paramref name="xml"/> keeping its whitespace (as signed), lets <paramref name="change"/> alter it, and returns it.</summary>
    public static string Tamper(string xml, Action<XmlDocument, XmlNamespaceManager> change)
    {
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        document.LoadXml(xml);
        var ns = new XmlNamespaceManager(document.NameTable);
        ns.AddNamespace("samlp", "urn:oasis:names:tc:SAML:2.0:protocol");
        ns.AddNamespace("saml", "urn:oasis:names:tc:SAML:2.0:assertion");
        ns.AddNamespace("ds", "http://www.w3.org/2000/09/xmldsig#");
        change(document, ns);
        return document.OuterXml;
    }

    /// <summary>The identity provider's metadata (unsigned), as served at <see cref="MetadataUrl"/>.</summary>
    public string Metadata()
    {
        var entity = new EntityDescriptor(new Saml2Configuration { Issuer = EntityId }, signMetadata: false)
        {
            IdPSsoDescriptor = new IdPSsoDescriptor
            {
                SigningCertificates = [X509CertificateLoader.LoadCertificate((PublishedCertificate ?? Certificate).Export(X509ContentType.Cert))],
                SingleSignOnServices = [new SingleSignOnService { Binding = ProtocolBindings.HttpRedirect, Location = new Uri(SsoUrl) }],
            },
        };
        return entity.ToXmlDocument().OuterXml;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.AbsoluteUri != MetadataUrl)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        Interlocked.Increment(ref _metadataFetches);
        if (BeforeMetadata is { } before)
        {
            await before(cancellationToken);
        }

        if (MetadataDown)
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ServeMetadata is { } serve ? serve(Metadata()) : Metadata(), Encoding.UTF8, "application/samlmetadata+xml"),
            RequestMessage = request,
        };
    }

    /// <summary>What a response asserts, and how it's signed; defaults make a valid one for <see cref="RequestId"/>.</summary>
    public sealed record Assertion
    {
        /// <summary>The response's <c>InResponseTo</c> (and, unless <see cref="ConfirmationInResponseTo"/> is set, the bearer confirmation's).</summary>
        public required string? RequestId { get; init; }

        public string NameId { get; init; } = "u-1";

        public string? NameIdFormat { get; init; } = Persistent;

        public Dictionary<string, string[]> Attributes { get; init; } = [];

        public string Audience { get; init; } = SpEntityId;

        public string Recipient { get; init; } = AcsUrl;

        public string? Destination { get; init; } = AcsUrl;

        public string Issuer { get; init; } = EntityId;

        /// <summary>The response's issuer, when other than the assertion's.</summary>
        public string? ResponseIssuer { get; init; }

        public string? ConfirmationInResponseTo { get; init; }

        /// <summary>Start of the validity period, from now.</summary>
        public TimeSpan ValidFrom { get; init; } = TimeSpan.FromMinutes(-1);

        public TimeSpan ValidFor { get; init; } = TimeSpan.FromMinutes(5);

        public Saml2AuthnResponseSignTypes Sign { get; init; } = Saml2AuthnResponseSignTypes.SignAssertion;

        public bool Unsigned { get; init; }

        public X509Certificate2? SignWith { get; init; }

        public bool Sha1 { get; init; }

        public X509Certificate2? EncryptFor { get; init; }

        /// <summary>Content encryption algorithm (default: the library's, AES-256-CBC).</summary>
        public string? DataEncryption { get; init; }

        /// <summary>Key transport algorithm (default: the library's, RSA-OAEP).</summary>
        public string? KeyEncryption { get; init; }

        /// <summary>Subject confirmations put before the valid bearer one.</summary>
        public Saml2SubjectConfirmation[] ConfirmationsBefore { get; init; } = [];

        public Saml2StatusCodes Status { get; init; } = Saml2StatusCodes.Success;
    }
}
