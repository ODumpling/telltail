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
/// A failed fetch is retried after <see cref="RetryAfterFailure"/>, not sooner: until then the metadata fetched before
/// is kept, or, with none, sign-in fails at once without another request. Configured certificates, when set, are
/// trusted instead of the metadata's; without them, a signature no metadata certificate verifies fetches the metadata
/// early (<see cref="RefreshEarlyAsync"/>) to pick up a rotated certificate.
/// <para>
/// Fetches run on the application's stopping token (and <see cref="FetchTimeout"/>), never on the request's: a client
/// that gives up can't cancel the fetch every request waiting behind it needs, nor waste an early refresh.
/// </para>
/// </summary>
internal sealed class SamlIdentityProvider(
    IOptions<SamlOptions> options, IHttpClientFactory clients, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<SamlIdentityProvider> logger)
{
    public const string HttpClientName = "TellTail.Saml.Metadata";

    internal const int MaxMetadataBytes = 1024 * 1024;

    /// <summary>The whole budget of a fetch: the metadata client has no retries.</summary>
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Least time between fetches after a failed one, and between early refreshes.</summary>
    internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);

    private const string MetadataNamespace = "urn:oasis:names:tc:SAML:2.0:metadata";

    private readonly SemaphoreSlim _refresh = new(1, 1);

    /// <summary>The metadata as last fetched, and when to fetch it again, replaced together.</summary>
    private Fetched _fetched = new(null, 0);

    /// <summary>The identity provider as configured, without metadata.</summary>
    private SamlIdpDescriptor? _configured;

    /// <summary>UTC ticks before which <see cref="RefreshEarlyAsync"/> doesn't fetch.</summary>
    private long _earlyRefreshAt;

    private SamlOptions Options => options.Value;

    /// <summary>Whether a signature no certificate verifies may mean a rotated certificate the metadata now has.</summary>
    public bool CanRefreshCertificates => Options.IdpMetadataUri is not null && Options.IdpCertificates.Count == 0;

    public async Task<SamlIdpDescriptor> GetAsync(CancellationToken cancellationToken)
    {
        if (Options.IdpMetadataUri is not { } url)
        {
            return _configured ??= new SamlIdpDescriptor(Options.IdpEntityId!, Options.IdpSsoUri!, Options.IdpCertificates);
        }

        if (Fresh() is { } fresh)
        {
            return fresh;
        }

        await _refresh.WaitAsync(cancellationToken);
        try
        {
            if (Fresh() is { } current)
            {
                return current;
            }

            return await RefreshAsync(url, Volatile.Read(ref _fetched).Metadata);
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>
    /// Fetches the metadata again ahead of time, at most once per <see cref="RetryAfterFailure"/>, when a response's
    /// signature matched none of <paramref name="used"/>'s certificates; the new descriptor when its certificates
    /// differ, else null. A caller that gives up before the fetch starts gives its turn back; a fetch that fails
    /// keeps it taken, so a down metadata server isn't asked again at every forged response.
    /// </summary>
    public async Task<SamlIdpDescriptor?> RefreshEarlyAsync(SamlIdpDescriptor used, CancellationToken cancellationToken)
    {
        if (!CanRefreshCertificates || Options.IdpMetadataUri is not { } url)
        {
            return null;
        }

        var now = time.GetUtcNow().UtcTicks;
        var allowedAt = Volatile.Read(ref _earlyRefreshAt);
        var taken = now + RetryAfterFailure.Ticks;
        if (now < allowedAt || Interlocked.CompareExchange(ref _earlyRefreshAt, taken, allowedAt) != allowedAt)
        {
            return null;
        }

        try
        {
            await _refresh.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Nothing was fetched: the next response with an unknown signature may.
            Interlocked.CompareExchange(ref _earlyRefreshAt, allowedAt, taken);
            throw;
        }

        try
        {
            var current = Volatile.Read(ref _fetched).Metadata;
            if (current is not null && current != used && !SameCertificates(current, used))
            {
                // Another request refreshed it meanwhile.
                return current;
            }

            logger.LogInformation("A SAML response's signature matched no known certificate of the identity provider: fetching its metadata early");
            var fetched = await RefreshAsync(url, current);
            return SameCertificates(fetched, used) ? null : fetched;
        }
        catch (SamlUnavailableException)
        {
            return null;
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>The metadata when it needn't be fetched yet; throws when the last fetch failed with nothing fetched before.</summary>
    private SamlIdpDescriptor? Fresh()
    {
        var fetched = Volatile.Read(ref _fetched);
        if (time.GetUtcNow().UtcTicks >= fetched.RefreshAt)
        {
            return null;
        }

        return fetched.Metadata ?? throw new SamlUnavailableException("The identity provider's metadata can't be fetched (retried after a minute).");
    }

    /// <summary>
    /// Fetches the metadata (holding <see cref="_refresh"/>, until the application stops or <see cref="FetchTimeout"/>);
    /// on failure keeps <paramref name="current"/>, or throws without one.
    /// </summary>
    private async Task<SamlIdpDescriptor> RefreshAsync(Uri url, SamlIdpDescriptor? current)
    {
        var stopping = lifetime.ApplicationStopping;
        try
        {
            var fetched = await FetchAsync(url, stopping);
            Volatile.Write(ref _fetched, new Fetched(fetched, (time.GetUtcNow() + Options.IdpMetadataRefreshInterval).UtcTicks));
            return fetched;
        }
        catch (Exception e) when (!stopping.IsCancellationRequested)
        {
            Volatile.Write(ref _fetched, new Fetched(current, (time.GetUtcNow() + RetryAfterFailure).UtcTicks));
            if (current is null)
            {
                logger.LogError(e, "Can't fetch the SAML identity provider's metadata from {Url}: SAML sign-in is unavailable (retried in {Retry})", url, RetryAfterFailure);
                throw new SamlUnavailableException("The identity provider's metadata can't be fetched.", e);
            }

            logger.LogWarning(e, "Can't refresh the SAML identity provider's metadata from {Url}; keeping the metadata fetched before", url);
            return current;
        }
    }

    /// <summary>The metadata fetched (null: none yet) and the UTC ticks before which it isn't fetched again (0: fetch now).</summary>
    private sealed record Fetched(SamlIdpDescriptor? Metadata, long RefreshAt);

    private static bool SameCertificates(SamlIdpDescriptor a, SamlIdpDescriptor b) =>
        a.Certificates.Select(c => c.Thumbprint).Order(StringComparer.Ordinal).SequenceEqual(b.Certificates.Select(c => c.Thumbprint).Order(StringComparer.Ordinal), StringComparer.Ordinal);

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

        // The library reads it with DTDs prohibited and no resolver (no external entities), as SelectEntity does.
        var entity = new EntityDescriptor().ReadIdPSsoDescriptor(SelectEntity(xml));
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
            throw new InvalidOperationException($"The metadata is for entity {entity.EntityId}, not {Options.Section}:IdpEntityId {expected}.");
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

    /// <summary>
    /// The metadata's <c>EntityDescriptor</c>: the document itself, or, in an <c>EntitiesDescriptor</c> aggregate, the
    /// one whose entity ID is <see cref="SamlOptions.IdpEntityId"/> (the library would take the first one).
    /// </summary>
    private string SelectEntity(string xml)
    {
        var document = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
        using (var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
        {
            document.Load(reader);
        }

        var root = document.DocumentElement;
        if (root is not { LocalName: "EntitiesDescriptor", NamespaceURI: MetadataNamespace })
        {
            return xml;
        }

        if (Options.IdpEntityId is not { } expected)
        {
            throw new InvalidOperationException(
                $"The metadata is an EntitiesDescriptor aggregate: set {Options.Section}:IdpEntityId to the identity provider's entity ID to pick its EntityDescriptor.");
        }

        var matches = root.GetElementsByTagName("EntityDescriptor", MetadataNamespace).OfType<XmlElement>()
            .Where(e => string.Equals(e.GetAttribute("entityID"), expected, StringComparison.Ordinal))
            .ToList();
        return matches switch
        {
            [var only] => only.OuterXml,
            [] => throw new InvalidOperationException($"The metadata aggregate has no EntityDescriptor for {Options.Section}:IdpEntityId {expected}."),
            _ => throw new InvalidOperationException($"The metadata aggregate has several EntityDescriptors for {Options.Section}:IdpEntityId {expected}."),
        };
    }
}

/// <summary>What a validated SAML response says about the user, carried from the assertion consumer to the sign-in.</summary>
/// <param name="RequestId">The sign-in request it answers (its <c>InResponseTo</c>).</param>
/// <param name="Issuer">The identity provider's entity ID.</param>
/// <param name="UserName">The only value of <see cref="SamlOptions.UserNameAttribute"/>, else the NameID; null when that attribute has none or several.</param>
/// <param name="Groups">The values of <see cref="SamlOptions.RoleAttribute"/>, each once: role mapping and access policies read them.</param>
/// <param name="GroupsOmitted">
/// The identity provider left the groups out for being too many (Microsoft Entra ID's <c>groups.link</c> attribute instead):
/// the user's groups as recorded before stay.
/// </param>
/// <param name="AssertionId">
/// In the ticket to <c>/complete</c>, the assertion whose recorded groups (<see cref="SamlReplayGuard.TakeGroupsAsync"/>)
/// stand in for <see cref="Groups"/>, of which the ticket keeps only those the role mapping lists: its URL can't carry many.
/// </param>
internal sealed record SamlIdentity(
    string RequestId, string Issuer, string NameId, string? NameIdFormat, string? UserName, string? Email, string[] Groups, bool GroupsOmitted = false, string? AssertionId = null);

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

    private readonly ITimeLimitedDataProtector _state = protection.CreateProtector("TellTail.Saml.State", options.Value.Purposes).ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _ticket = protection.CreateProtector("TellTail.Saml.Ticket", options.Value.Purposes).ToTimeLimitedDataProtector();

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
    /// valid), the conditions (validity period with <see cref="SamlOptions.ClockSkew"/>, audience) and decrypts an
    /// encrypted assertion (RSA-OAEP and AES only); then the algorithms, issuers, destination, bearer confirmation
    /// (recipient, validity, <c>InResponseTo</c>) and NameID are checked here, on the library's validated assertion only.
    /// A signature no certificate verifies fetches the identity provider's metadata early, once, in case it rotated its
    /// certificate (<see cref="SamlIdentityProvider.RefreshEarlyAsync"/>).
    /// </summary>
    public async Task<SamlValidation> ValidateAsync(string samlResponse, CancellationToken cancellationToken)
    {
        var provider = await idp.GetAsync(cancellationToken);
        var validation = Validate(provider, samlResponse, out var unverifiedSignature);
        if (unverifiedSignature && idp.CanRefreshCertificates && await idp.RefreshEarlyAsync(provider, cancellationToken) is { } refreshed)
        {
            logger.LogInformation("Validating the SAML response again with the identity provider's new certificates");
            validation = Validate(refreshed, samlResponse, out _);
        }

        return validation;
    }

    private SamlValidation Validate(SamlIdpDescriptor provider, string samlResponse, out bool unverifiedSignature)
    {
        unverifiedSignature = false;
        var config = Configuration(provider);
        var response = new AuthnResponse(config, time, Options.ClockSkew);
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
            unverifiedSignature = e is InvalidSignatureException;

            // By exception type only: the library's messages quote values from the response.
            return Refused(e switch
            {
                Refusal refusal => refusal.Reason,
                InvalidSignatureException or CryptographicException => "invalid or missing signature",
                SecurityTokenInvalidAudienceException => "wrong audience",
                SecurityTokenExpiredException or SecurityTokenNotYetValidException or SecurityTokenNoExpirationException => "expired or not yet valid",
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
            logger.LogWarning("SAML response refused: signed with {Algorithm} ({Setting} is off)", weak, $"{Options.Section}:AllowSha1");
            return Refused("signed with SHA-1");
        }

        // Stricter than the spec, on purpose: the response's Issuer is required. SAML profiles (4.1.4.2) let an unsigned
        // response around an unencrypted assertion leave it out, but the identity providers TellTail supports send it.
        if (!string.Equals(response.Issuer, provider.EntityId, StringComparison.Ordinal))
        {
            logger.LogWarning("SAML response refused: the response's issuer is {Issuer}, not {EntityId}", response.Issuer, provider.EntityId);
            return Refused("wrong issuer");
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

        // A signed response must say where it was sent (SAML bindings 3.5.5.2), or it could be posted to another service provider.
        if (response.Destination is null && HasSignature(response.XmlDocument.DocumentElement))
        {
            logger.LogWarning("SAML response refused: the response is signed but has no Destination");
            return Refused("signed response without a destination");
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

        var format = nameId.Format?.OriginalString;
        if (format == SamlOptions.TransientNameIdFormat)
        {
            logger.LogWarning("SAML response refused: a transient NameID can't identify a user; have the identity provider send a persistent one");
            return Refused("transient NameID");
        }

        if (!IsAcceptedNameIdFormat(format))
        {
            logger.LogWarning(
                "SAML response refused: its NameID format is {Format}, not {Expected} ({Setting})",
                format ?? "(none)",
                Options.NameIdFormat,
                $"{Options.Section}:NameIdFormat");
            return Refused("wrong NameID format");
        }

        var attributes = assertion.Statements.OfType<Saml2AttributeStatement>().SelectMany(s => s.Attributes).ToList();
        string[] Values(string? name) =>
            name is null ? [] : [.. attributes.Where(a => a.Name == name).SelectMany(a => a.Values).Where(v => !string.IsNullOrEmpty(v))];

        var userName = Options.UserNameAttribute is { Length: > 0 } userNameAttribute
            ? Values(userNameAttribute) is [var only] ? only : null
            : nameId.Value;
        var email = Values(Options.EmailAttribute) is [var address] ? address.Trim() : null;
        var groups = Values(Options.RoleAttribute).Distinct(StringComparer.Ordinal).ToArray();

        var expires = new[] { conditionsEnd, confirmation.SubjectConfirmationData.NotOnOrAfter ?? conditionsEnd }.Max();
        // Group overage: Microsoft Entra ID sends a link in place of its groups claim (not of another, such as its roles).
        var omitted = groups.Length == 0
            && (Options.RoleAttribute == "groups" || Options.RoleAttribute.EndsWith("/claims/groups", StringComparison.OrdinalIgnoreCase))
            && attributes.Any(a => a.Name.EndsWith("/claims/groups.link", StringComparison.OrdinalIgnoreCase) || a.Name == "groups.link");
        var identity = new SamlIdentity(requestId, provider.EntityId, nameId.Value, format, userName, email, groups, omitted);
        return new SamlValidation(identity, assertion.Id.Value, new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)) + Options.ClockSkew, null);

        static SamlValidation Refused(string reason) => new(null, null, default, reason);
    }

    /// <summary>
    /// Whether a NameID of <paramref name="format"/> may sign in: any (but transient) when <see cref="SamlOptions.NameIdFormat"/>
    /// is empty, else that format only, or none or unspecified with <see cref="SamlOptions.AllowUnspecifiedNameIdFormat"/>.
    /// </summary>
    private bool IsAcceptedNameIdFormat(string? format) =>
        Options.NameIdFormat.Length == 0
        || string.Equals(format, Options.NameIdFormat, StringComparison.Ordinal)
        || (Options.AllowUnspecifiedNameIdFormat && (format is null || format == SamlOptions.UnspecifiedNameIdFormat));

    private static bool HasSignature(XmlElement? element) =>
        element?.ChildNodes.OfType<XmlElement>().Any(e => e.LocalName == "Signature" && e.NamespaceURI == SignedXml.XmlDsigNamespaceUrl) == true;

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

    /// <summary>When a state cookie's sign-in expires (so the oldest is the first to expire); null when it's unreadable or expired.</summary>
    public DateTimeOffset? StateExpiry(string? cookie)
    {
        if (string.IsNullOrEmpty(cookie))
        {
            return null;
        }

        try
        {
            _state.Unprotect(cookie, out var expires);
            return expires > time.GetUtcNow() ? expires : null;
        }
        catch (CryptographicException)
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

    /// <summary>Why the library's validation was stopped here: <see cref="Reason"/> is the audited refusal.</summary>
    private sealed class Refusal(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }

    /// <summary>
    /// The library's response, with TellTail's checks inside its validation: only RSA-OAEP key transport and AES content
    /// encryption are decrypted, and the subject confirmation's expiry allows for the clock skew. It also exposes the
    /// assertion element the library validated, to check its signature's algorithms.
    /// </summary>
    private sealed class AuthnResponse(Saml2Configuration config, TimeProvider time, TimeSpan clockSkew) : Saml2AuthnResponse(config)
    {
        private const string XmlEncryptionNamespace = "http://www.w3.org/2001/04/xmlenc#";

        private const string AssertionNamespace = "urn:oasis:names:tc:SAML:2.0:assertion";

        /// <summary>Content encryption decrypted: AES (CBC, still the default of most identity providers, or GCM).</summary>
        private static readonly string[] DataEncryption =
        [
            "http://www.w3.org/2001/04/xmlenc#aes128-cbc", "http://www.w3.org/2001/04/xmlenc#aes192-cbc", "http://www.w3.org/2001/04/xmlenc#aes256-cbc",
            "http://www.w3.org/2009/xmlenc11#aes128-gcm", "http://www.w3.org/2009/xmlenc11#aes192-gcm", "http://www.w3.org/2009/xmlenc11#aes256-gcm",
        ];

        /// <summary>Key transport decrypted: RSA-OAEP only (never RSA PKCS#1 v1.5, rsa-1_5, open to padding oracles).</summary>
        private static readonly string[] KeyTransport = ["http://www.w3.org/2001/04/xmlenc#rsa-oaep-mgf1p", "http://www.w3.org/2009/xmlenc11#rsa-oaep"];

        public XmlElement? AssertionElement => Status == Saml2StatusCodes.Success ? GetAssertionElement() : null;

        protected override void DecryptMessage()
        {
            // Before decrypting, and again for what decrypting revealed (an encrypted NameID inside the assertion).
            CheckEncryptionAlgorithms();
            base.DecryptMessage();
            CheckEncryptionAlgorithms();
        }

        /// <summary>
        /// The library's expiry check, which looks at the first confirmation only: here, refused when every confirmation
        /// has expired (allowing for the clock skew), so a valid bearer one after an expired or other one still counts.
        /// <see cref="IsValidBearer"/> checks them fully later, and one of them must pass.
        /// </summary>
        protected override void ValidateSubjectConfirmationExpiration(XmlElement subjectElement)
        {
            var confirmations = subjectElement.ChildNodes.OfType<XmlElement>()
                .Where(e => e.LocalName == "SubjectConfirmation" && e.NamespaceURI == AssertionNamespace)
                .ToList();
            if (confirmations.Count > 0 && confirmations.All(Expired))
            {
                throw new Refusal("expired or not yet valid");
            }

            bool Expired(XmlElement confirmation) =>
                confirmation["SubjectConfirmationData", AssertionNamespace]?.GetAttribute("NotOnOrAfter") is { Length: > 0 } value
                && DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var notOnOrAfter)
                && notOnOrAfter + clockSkew <= time.GetUtcNow();
        }

        private void CheckEncryptionAlgorithms()
        {
            foreach (var encrypted in XmlDocument.GetElementsByTagName("*", XmlEncryptionNamespace).OfType<XmlElement>().ToList())
            {
                var allowed = encrypted.LocalName switch
                {
                    "EncryptedData" => DataEncryption,
                    "EncryptedKey" => KeyTransport,
                    _ => null,
                };
                if (allowed is not null && !allowed.Contains(encrypted["EncryptionMethod", XmlEncryptionNamespace]?.GetAttribute("Algorithm"), StringComparer.Ordinal))
                {
                    throw new Refusal("encrypted with an algorithm TellTail doesn't accept");
                }
            }
        }
    }
}

/// <summary>
/// Remembers used SAML assertions and sign-in requests in the metadata store until they expire, so each is used once,
/// across every node.
/// </summary>
internal sealed class SamlReplayGuard(MetadataDbContext db, TimeProvider time, ILogger<SamlReplayGuard> logger)
{
    /// <summary>
    /// Records <paramref name="id"/> of <paramref name="kind"/> from <paramref name="issuer"/>, with an assertion's
    /// <paramref name="groups"/> for <see cref="TakeGroupsAsync"/>; false when it was used already (or couldn't be recorded).
    /// </summary>
    public async Task<bool> TryUseAsync(
        string kind, string issuer, string id, DateTimeOffset expiresAt, CancellationToken cancellationToken, IReadOnlyList<string>? groups = null)
    {
        var key = Key(kind, issuer, id);
        var now = time.GetUtcNow();
        await db.UsedSamlMessages.Where(m => m.ExpiresAt < now).ExecuteDeleteAsync(cancellationToken);
        if (await db.UsedSamlMessages.AnyAsync(m => m.Id == key, cancellationToken))
        {
            return false;
        }

        db.UsedSamlMessages.Add(new UsedSamlMessage { Id = key, ExpiresAt = expiresAt.ToUniversalTime(), Groups = groups is null ? null : [.. groups] });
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

    /// <summary>
    /// The groups <see cref="TryUseAsync"/> recorded with assertion <paramref name="id"/>, cleared from its record (kept no
    /// longer than the sign-in needs them); null when there are none (any more).
    /// </summary>
    public async Task<List<string>?> TakeGroupsAsync(string issuer, string id, CancellationToken cancellationToken)
    {
        var key = Key("assertion", issuer, id);
        var now = time.GetUtcNow();
        var groups = await db.UsedSamlMessages.AsNoTracking()
            .Where(m => m.Id == key && m.ExpiresAt >= now)
            .Select(m => m.Groups)
            .FirstOrDefaultAsync(cancellationToken);
        if (groups is not null)
        {
            await db.UsedSamlMessages.Where(m => m.Id == key).ExecuteUpdateAsync(s => s.SetProperty(m => m.Groups, (List<string>?)null), cancellationToken);
        }

        return groups;
    }

    internal static string Key(string kind, string issuer, string id) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}\n{issuer}\n{id}")));
}
