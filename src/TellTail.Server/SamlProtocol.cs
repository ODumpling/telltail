using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Cryptography;
using ITfoxtec.Identity.Saml2.Schemas;
using ITfoxtec.Identity.Saml2.Schemas.Metadata;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Tokens.Saml2;
using TellTail.Data;
using TellTail.Data.Users;
using SamlHttpRequest = ITfoxtec.Identity.Saml2.Http.HttpRequest;

namespace TellTail.Server;

/// <summary>The identity provider as TellTail trusts it: its entity ID, where sign-in starts, and the certificates its signatures must match.</summary>
internal sealed record SamlIdpDescriptor(string EntityId, Uri SsoUrl, IReadOnlyList<X509Certificate2> Certificates);

/// <summary>The identity provider's metadata could neither be fetched nor was any fetched before.</summary>
internal sealed class SamlUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The identity provider's settings: from <see cref="SamlOptions"/>, or fetched from <see cref="SamlOptions.IdpMetadataUrl"/>
/// (HTTPS only, at most <see cref="MaxMetadataBytes"/>) and kept for <see cref="SamlOptions.IdpMetadataRefreshInterval"/>.
/// A failed refresh keeps the metadata fetched before (retried after a minute); configured certificates, when set, are
/// trusted instead of the metadata's.
/// </summary>
internal sealed class SamlIdentityProvider(IOptions<SamlOptions> options, IHttpClientFactory clients, TimeProvider time, ILogger<SamlIdentityProvider> logger)
{
    public const string HttpClientName = "TellTail.Saml.Metadata";

    internal const int MaxMetadataBytes = 1024 * 1024;

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _refresh = new(1, 1);
    private SamlIdpDescriptor? _current;
    private DateTimeOffset _refreshAt;

    private SamlOptions Options => options.Value;

    public async Task<SamlIdpDescriptor> GetAsync(CancellationToken cancellationToken)
    {
        if (Options.IdpMetadataUri is not { } url)
        {
            return _current ??= new SamlIdpDescriptor(Options.IdpEntityId!, Options.IdpSsoUri!, Options.IdpCertificates);
        }

        if (Volatile.Read(ref _current) is { } fresh && time.GetUtcNow() < _refreshAt)
        {
            return fresh;
        }

        await _refresh.WaitAsync(cancellationToken);
        try
        {
            var current = _current;
            if (current is not null && time.GetUtcNow() < _refreshAt)
            {
                return current;
            }

            try
            {
                var fetched = await FetchAsync(url, cancellationToken);
                _current = fetched;
                _refreshAt = time.GetUtcNow() + Options.IdpMetadataRefreshInterval;
                return fetched;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                if (current is null)
                {
                    logger.LogError(e, "Can't fetch the SAML identity provider's metadata from {Url}: SAML sign-in is unavailable", url);
                    throw new SamlUnavailableException("The identity provider's metadata can't be fetched.", e);
                }

                logger.LogWarning(e, "Can't refresh the SAML identity provider's metadata from {Url}; keeping the metadata fetched before", url);
                _refreshAt = time.GetUtcNow() + RetryAfterFailure;
                return current;
            }
        }
        finally
        {
            _refresh.Release();
        }
    }

    private async Task<SamlIdpDescriptor> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FetchTimeout);
        var client = clients.CreateClient(HttpClientName);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();

        // Redirects are followed, but never off HTTPS.
        if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException($"The metadata request was redirected to {final.Scheme}, not https.");
        }

        if (response.Content.Headers.ContentLength > MaxMetadataBytes)
        {
            throw new InvalidOperationException($"The metadata is larger than {MaxMetadataBytes} bytes.");
        }

        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + read > MaxMetadataBytes)
            {
                throw new InvalidOperationException($"The metadata is larger than {MaxMetadataBytes} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var xml = await reader.ReadToEndAsync(timeout.Token);

        // The library reads it with DTDs prohibited and no resolver (no external entities).
        var entity = new EntityDescriptor().ReadIdPSsoDescriptor(xml);
        if (entity.IdPSsoDescriptor is not { } idp)
        {
            throw new InvalidOperationException("The metadata has no IDPSSODescriptor.");
        }

        if (string.IsNullOrWhiteSpace(entity.EntityId))
        {
            throw new InvalidOperationException("The metadata has no entityID.");
        }

        if (Options.IdpEntityId is { } expected && !string.Equals(expected, entity.EntityId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The metadata is for entity {entity.EntityId}, not {SamlOptions.SectionName}:IdpEntityId {expected}.");
        }

        var sso = idp.SingleSignOnServices?.FirstOrDefault(s => s.Binding == ProtocolBindings.HttpRedirect)?.Location
            ?? throw new InvalidOperationException("The metadata has no single sign-on service for the HTTP-Redirect binding.");
        if (sso.Scheme is not ("https" or "http"))
        {
            throw new InvalidOperationException($"The metadata's single sign-on URL {sso} isn't http(s).");
        }

        IReadOnlyList<X509Certificate2> certificates = Options.IdpCertificates.Count > 0 ? Options.IdpCertificates : [.. idp.SigningCertificates ?? []];
        if (certificates.Count == 0)
        {
            throw new InvalidOperationException("The metadata has no signing certificate.");
        }

        logger.LogInformation(
            "Fetched the SAML identity provider's metadata from {Url}: entity {EntityId}, {Certificates} signing certificate(s)", url, entity.EntityId, certificates.Count);
        return new SamlIdpDescriptor(entity.EntityId, sso, certificates);
    }
}

/// <summary>What a validated SAML response says about the user, carried from the assertion consumer to the sign-in.</summary>
/// <param name="RequestId">The sign-in request it answers (its <c>InResponseTo</c>).</param>
/// <param name="Issuer">The identity provider's entity ID.</param>
/// <param name="UserName">The only value of <see cref="SamlOptions.UserNameAttribute"/>, else the NameID; null when that attribute has none or several.</param>
/// <param name="Groups">The values of <see cref="SamlOptions.RoleAttribute"/> that <see cref="SamlOptions.Roles"/> maps.</param>
internal sealed record SamlIdentity(string RequestId, string Issuer, string NameId, string? NameIdFormat, string? UserName, string? Email, string[] Groups);

/// <summary>A validated assertion (<see cref="Identity"/>), or why the response was refused.</summary>
internal sealed record SamlValidation(SamlIdentity? Identity, string? AssertionId, DateTimeOffset ExpiresAt, string? Refusal);

/// <summary>
/// TellTail as a SAML service provider, on top of ITfoxtec.Identity.Saml2 (which validates the XML signatures and the
/// assertion's conditions): sign-in requests, response validation (plus the checks the library leaves to its caller),
/// the browser-bound sign-in state and TellTail's metadata.
/// </summary>
internal sealed class SamlServiceProvider(
    IOptions<SamlOptions> options,
    SamlIdentityProvider idp,
    IDataProtectionProvider protection,
    TimeProvider time,
    ILogger<SamlServiceProvider> logger)
{
    /// <summary>Each started sign-in's state cookie is this followed by its request ID.</summary>
    public const string StateCookiePrefix = "TellTail.Saml.";

    /// <summary>Longest <c>SAMLResponse</c> form value taken (base64).</summary>
    public const int MaxResponseLength = 512 * 1024;

    /// <summary>How long a started sign-in may take at the identity provider.</summary>
    internal static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(15);

    /// <summary>How long the browser has to bring a validated response from the assertion consumer to the sign-in.</summary>
    internal static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(2);

    private const string Bearer = "urn:oasis:names:tc:SAML:2.0:cm:bearer";

    private static readonly string[] StrongSignatures =
    [
        Saml2SecurityAlgorithms.RsaSha256Signature, Saml2SecurityAlgorithms.RsaSha384Signature, Saml2SecurityAlgorithms.RsaSha512Signature,
        Saml2SecurityAlgorithms.RsaPssSha256Signature, Saml2SecurityAlgorithms.EcdsaSha256Signature, Saml2SecurityAlgorithms.EcdsaSha384Signature,
        Saml2SecurityAlgorithms.EcdsaSha512Signature,
    ];

    private static readonly string[] StrongDigests = [Saml2SecurityAlgorithms.Sha256Digest, Saml2SecurityAlgorithms.Sha384Digest, Saml2SecurityAlgorithms.Sha512Digest];

    private readonly ITimeLimitedDataProtector _state = protection.CreateProtector("TellTail.Saml.State").ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _ticket = protection.CreateProtector("TellTail.Saml.Ticket").ToTimeLimitedDataProtector();

    private SamlOptions Options => options.Value;

    /// <summary>Starts a sign-in: the identity provider URL to send the browser to (HTTP-Redirect binding) and the request's ID.</summary>
    public async Task<(Uri Location, string RequestId)> CreateRequestAsync(CancellationToken cancellationToken)
    {
        var provider = await idp.GetAsync(cancellationToken);
        var request = new Saml2AuthnRequest(Configuration(provider))
        {
            AssertionConsumerServiceUrl = new Uri(Options.AcsUrl),
            ProtocolBinding = ProtocolBindings.HttpPost,
            NameIdPolicy = Options.NameIdFormat.Length == 0 ? new NameIdPolicy { AllowCreate = true } : new NameIdPolicy { AllowCreate = true, Format = Options.NameIdFormat },
        };
        var binding = new Saml2RedirectBinding().Bind(request);
        return (binding.RedirectLocation, request.IdAsString);
    }

    /// <summary>
    /// Validates a posted <c>SAMLResponse</c> (base64): the library checks the XML signatures against the identity
    /// provider's certificates (a signed assertion, or a signed response holding it; any signature present must be
    /// valid), the issuer, the conditions (validity period with <see cref="SamlOptions.ClockSkew"/>, audience) and decrypts
    /// an encrypted assertion; then the algorithms, destination, assertion issuer, bearer confirmation (recipient,
    /// validity, <c>InResponseTo</c>) and NameID are checked here, on the library's validated assertion only.
    /// </summary>
    public async Task<SamlValidation> ValidateAsync(string samlResponse, CancellationToken cancellationToken)
    {
        var provider = await idp.GetAsync(cancellationToken);
        var config = Configuration(provider);
        var response = new AuthnResponse(config);
        response.Saml2SecurityTokenHandler.TokenValidationParameters.ClockSkew = Options.ClockSkew;
        var request = new SamlHttpRequest { Method = "POST", Form = new NameValueCollection { ["SAMLResponse"] = samlResponse } };
        try
        {
            new Saml2PostBinding().Unbind(request, response);
        }
        catch (Exception e)
        {
            var status = StatusOf(config, request);
            if (status is { } refusedStatus && refusedStatus != Saml2StatusCodes.Success)
            {
                logger.LogInformation("SAML sign-in refused: the identity provider answered {Status}", refusedStatus);
                return Refused($"the identity provider answered {refusedStatus}");
            }

            logger.LogWarning("SAML response refused ({Type}): {Message}", e.GetType().Name, e.Message);
            return Refused(e switch
            {
                InvalidSignatureException or CryptographicException => "invalid or missing signature",
                SecurityTokenInvalidAudienceException => "wrong audience",
                SecurityTokenExpiredException or SecurityTokenNotYetValidException or SecurityTokenNoExpirationException => "expired or not yet valid",
                Saml2RequestException when e.Message.Contains("expired", StringComparison.OrdinalIgnoreCase) => "expired or not yet valid",
                Saml2RequestException when e.Message.Contains("Issuer", StringComparison.Ordinal) => "wrong issuer",
                FormatException or XmlException => "malformed response",
                _ => "invalid response",
            });
        }

        if (response.Status != Saml2StatusCodes.Success || response.Saml2SecurityToken?.Assertion is not { } assertion)
        {
            return Refused($"the identity provider answered {response.Status}");
        }

        if (WeakAlgorithm(response) is { } weak)
        {
            logger.LogWarning("SAML response refused: signed with {Algorithm} ({Setting} is off)", weak, $"{SamlOptions.SectionName}:AllowSha1");
            return Refused("signed with SHA-1");
        }

        if (!string.Equals(assertion.Issuer?.Value, provider.EntityId, StringComparison.Ordinal))
        {
            logger.LogWarning("SAML response refused: the assertion's issuer is {Issuer}, not {EntityId}", assertion.Issuer?.Value, provider.EntityId);
            return Refused("wrong issuer");
        }

        if (response.Destination is { } destination && !string.Equals(destination.OriginalString, Options.AcsUrl, StringComparison.Ordinal))
        {
            logger.LogWarning("SAML response refused: sent to {Destination}, not {AcsUrl}", destination.OriginalString, Options.AcsUrl);
            return Refused("wrong destination");
        }

        if (response.InResponseTo?.Value is not { Length: > 0 } requestId)
        {
            logger.LogWarning("SAML response refused: not an answer to a sign-in TellTail started (no InResponseTo; IdP-initiated sign-in isn't supported)");
            return Refused("unsolicited response (IdP-initiated sign-in isn't supported)");
        }

        // Required by the SAML Web Browser SSO profile, and checked by the library already.
        if (assertion.Conditions is not { NotOnOrAfter: { } conditionsEnd } conditions
            || !conditions.AudienceRestrictions.Any(r => r.Audiences.Contains(Options.EntityId!, StringComparer.Ordinal)))
        {
            logger.LogWarning("SAML response refused: the assertion has no validity period or isn't restricted to {EntityId}", Options.EntityId);
            return Refused("wrong audience");
        }

        var now = time.GetUtcNow();
        var confirmation = assertion.Subject?.SubjectConfirmations.FirstOrDefault(c => IsValidBearer(c, requestId, now));
        if (confirmation is null)
        {
            logger.LogWarning(
                "SAML response refused: no bearer confirmation for {AcsUrl}, answering request {RequestId} and valid now", Options.AcsUrl, requestId);
            return Refused("no valid subject confirmation (wrong recipient, request or time)");
        }

        if (assertion.Subject!.NameId is not { Value.Length: > 0 } nameId)
        {
            return Refused("the assertion has no NameID");
        }

        if (nameId.Format?.OriginalString == SamlOptions.TransientNameIdFormat)
        {
            logger.LogWarning("SAML response refused: a transient NameID can't identify a user; have the identity provider send a persistent one");
            return Refused("transient NameID");
        }

        var attributes = assertion.Statements.OfType<Saml2AttributeStatement>().SelectMany(s => s.Attributes).ToList();
        string[] Values(string? name) =>
            name is null ? [] : [.. attributes.Where(a => a.Name == name).SelectMany(a => a.Values).Where(v => !string.IsNullOrEmpty(v))];

        var userName = Options.UserNameAttribute is { Length: > 0 } userNameAttribute
            ? Values(userNameAttribute) is [var only] ? only : null
            : nameId.Value;
        var email = Values(Options.EmailAttribute) is [var address] ? address.Trim() : null;
        var mapped = Options.Roles.Values.SelectMany(v => v).ToHashSet(StringComparer.Ordinal);
        var groups = Values(Options.RoleAttribute).Where(mapped.Contains).Distinct(StringComparer.Ordinal).ToArray();

        var expires = new[] { conditionsEnd, confirmation.SubjectConfirmationData.NotOnOrAfter ?? conditionsEnd }.Max();
        var identity = new SamlIdentity(requestId, provider.EntityId, nameId.Value, nameId.Format?.OriginalString, userName, email, groups);
        return new SamlValidation(identity, assertion.Id.Value, new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)) + Options.ClockSkew, null);

        SamlValidation Refused(string reason) => new(null, null, default, reason);
    }

    /// <summary>
    /// A bearer confirmation for TellTail's assertion consumer URL, answering <paramref name="requestId"/> and valid at
    /// <paramref name="now"/> (within the clock skew).
    /// </summary>
    private bool IsValidBearer(Saml2SubjectConfirmation confirmation, string requestId, DateTimeOffset now) =>
        confirmation.Method?.OriginalString == Bearer
        && confirmation.SubjectConfirmationData is { } data
        && string.Equals(data.Recipient?.OriginalString, Options.AcsUrl, StringComparison.Ordinal)
        && string.Equals(data.InResponseTo?.Value, requestId, StringComparison.Ordinal)
        && data.NotOnOrAfter is { } notOnOrAfter && now - Options.ClockSkew < new DateTimeOffset(DateTime.SpecifyKind(notOnOrAfter, DateTimeKind.Utc))
        && (data.NotBefore is not { } notBefore || new DateTimeOffset(DateTime.SpecifyKind(notBefore, DateTimeKind.Utc)) <= now + Options.ClockSkew);

    /// <summary>
    /// A weak digest or signature algorithm among the signatures the library validated (the response's and the
    /// assertion's, each its element's own), or null. The library already limits signature methods to those
    /// <see cref="Configuration"/> allows; reference digests are checked here.
    /// </summary>
    private string? WeakAlgorithm(AuthnResponse response)
    {
        if (Options.AllowSha1)
        {
            return null;
        }

        foreach (var element in new[] { response.XmlDocument.DocumentElement, response.AssertionElement })
        {
            var signatures = element?.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == "Signature" && e.NamespaceURI == SignedXml.XmlDsigNamespaceUrl) ?? [];
            foreach (var signature in signatures)
            {
                var signed = new SignedXml(element!);
                signed.LoadXml(signature);
                if (!StrongSignatures.Contains(signed.SignedInfo!.SignatureMethod, StringComparer.Ordinal))
                {
                    return signed.SignedInfo.SignatureMethod;
                }

                foreach (var reference in signed.SignedInfo.References.OfType<Reference>())
                {
                    if (!StrongDigests.Contains(reference.DigestMethod, StringComparer.Ordinal))
                    {
                        return reference.DigestMethod;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>A refused response's status, read without validation (for the log only), or null when it can't be read.</summary>
    private static Saml2StatusCodes? StatusOf(Saml2Configuration config, SamlHttpRequest request)
    {
        var probe = new Saml2AuthnResponse(config);
        try
        {
            new Saml2PostBinding().ReadSamlResponse(request, probe);
        }
        catch (Exception)
        {
            // Status is read before anything that throws for an error response; a malformed one has none.
        }

        return probe.XmlDocument is null ? null : probe.Status;
    }

    /// <summary>TellTail's SAML metadata (unsigned; served over HTTPS).</summary>
    public string Metadata()
    {
        var certificate = Options.Certificate;
        var entity = new EntityDescriptor(new Saml2Configuration { Issuer = Options.EntityId }, signMetadata: false)
        {
            SPSsoDescriptor = new SPSsoDescriptor
            {
                AuthnRequestsSigned = Options.SignAuthnRequests,
                WantAssertionsSigned = true,
                SigningCertificates = Options.SignAuthnRequests && certificate is not null ? [certificate] : null,
                EncryptionCertificates = certificate is not null ? [certificate] : null,
                NameIDFormats = Options.NameIdFormat.Length == 0 ? null : [new Uri(Options.NameIdFormat)],
                AssertionConsumerServices = [new AssertionConsumerService { Binding = ProtocolBindings.HttpPost, Location = new Uri(Options.AcsUrl) }],
            },
        };
        return entity.ToXmlDocument().OuterXml;
    }

    /// <summary>The state cookie's value for a started sign-in: the request ID and where to go after, protected and time-limited.</summary>
    public string ProtectState(string requestId, string redirect) =>
        _state.Protect(JsonSerializer.Serialize(new State(requestId, redirect)), time.GetUtcNow() + StateLifetime);

    /// <summary>Where to go after the sign-in <paramref name="requestId"/>, when <paramref name="cookie"/> is its unexpired state; else null.</summary>
    public string? ReadState(string? cookie, string requestId)
    {
        if (string.IsNullOrEmpty(cookie))
        {
            return null;
        }

        try
        {
            var state = JsonSerializer.Deserialize<State>(_state.Unprotect(cookie, out var expires));
            return state is not null && expires > time.GetUtcNow() && string.Equals(state.RequestId, requestId, StringComparison.Ordinal) ? state.Redirect : null;
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A validated identity, protected for the trip from the assertion consumer to the sign-in (<see cref="TicketLifetime"/>).</summary>
    public string ProtectTicket(SamlIdentity identity) => _ticket.Protect(JsonSerializer.Serialize(identity), time.GetUtcNow() + TicketLifetime);

    public SamlIdentity? ReadTicket(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket))
        {
            return null;
        }

        try
        {
            var identity = JsonSerializer.Deserialize<SamlIdentity>(_ticket.Unprotect(ticket, out var expires));
            return expires > time.GetUtcNow() ? identity : null;
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="requestId"/> (from a response) can name a state cookie: an XML ID of reasonable length.</summary>
    public static bool IsRequestId(string requestId) =>
        requestId.Length is > 0 and <= 128 && requestId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private Saml2Configuration Configuration(SamlIdpDescriptor provider)
    {
        var certificate = Options.Certificate;
        var config = new Saml2Configuration
        {
            Issuer = Options.EntityId,
            SingleSignOnDestination = provider.SsoUrl,
            AllowedIssuer = provider.EntityId,
            SignatureAlgorithm = Saml2SecurityAlgorithms.RsaSha256Signature,
            SignatureValidationAlgorithms = [.. StrongSignatures, .. Options.AllowSha1 ? new[] { Saml2SecurityAlgorithms.RsaSha1Signature } : []],

            // The configured or metadata certificates are pinned: trusted as they are, with no chain or revocation check.
            CertificateValidationMode = System.ServiceModel.Security.X509CertificateValidationMode.None,
            RevocationMode = X509RevocationMode.NoCheck,
            AudienceRestricted = true,
            AllowedAudienceUris = [Options.EntityId!],
            SignAuthnRequest = Options.SignAuthnRequests,
            SigningCertificate = Options.SignAuthnRequests ? certificate : null,
            DecryptionCertificates = certificate is null ? [] : [certificate],

            // Replays are tracked across nodes in the metadata store (SamlReplayGuard), not by the library.
            DetectReplayedTokens = false,
        };
        config.SignatureValidationCertificates.AddRange(provider.Certificates);
        return config;
    }

    private sealed record State(string RequestId, string Redirect);

    /// <summary>Exposes the assertion element the library validated, to check its signature's algorithms.</summary>
    private sealed class AuthnResponse(Saml2Configuration config) : Saml2AuthnResponse(config)
    {
        public XmlElement? AssertionElement => Status == Saml2StatusCodes.Success ? GetAssertionElement() : null;
    }
}

/// <summary>
/// Remembers used SAML assertions and sign-in requests in the metadata store until they expire, so each is used once,
/// across every node.
/// </summary>
internal sealed class SamlReplayGuard(MetadataDbContext db, TimeProvider time, ILogger<SamlReplayGuard> logger)
{
    /// <summary>Records <paramref name="id"/> of <paramref name="kind"/> from <paramref name="issuer"/>; false when it was used already (or couldn't be recorded).</summary>
    public async Task<bool> TryUseAsync(string kind, string issuer, string id, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}\n{issuer}\n{id}")));
        var now = time.GetUtcNow();
        await db.UsedSamlMessages.Where(m => m.ExpiresAt < now).ExecuteDeleteAsync(cancellationToken);
        if (await db.UsedSamlMessages.AnyAsync(m => m.Id == key, cancellationToken))
        {
            return false;
        }

        db.UsedSamlMessages.Add(new UsedSamlMessage { Id = key, ExpiresAt = expiresAt.ToUniversalTime() });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException e)
        {
            // Another node (or request) recorded it first, or the store refused: refused either way.
            db.ChangeTracker.Clear();
            logger.LogWarning(e, "Couldn't record a used SAML {Kind}", kind);
            return false;
        }
    }
}
