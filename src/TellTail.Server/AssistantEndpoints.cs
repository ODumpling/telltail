using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Data;
using TellTail.Data.Assistant;
using TellTail.Data.Audit;
using TellTail.Data.Computed;
using TellTail.Data.LookupTables;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// The natural-language assistant (<c>/api/assistant</c>), off until an Admin sets an endpoint and turns it on:
/// <list type="bullet">
/// <item><c>GET</c> (Viewers): whether it is on, and whether data sharing is, so the UI shows its buttons.</item>
/// <item><c>POST /query</c> (Viewers): a question → a TQL query checked with the parser (asked again once if it doesn't
/// parse), returned for the user to edit and run; sends the question, the current query and property names only.</item>
/// <item><c>POST /explain-query</c> (Viewers): why a query doesn't parse; sends the query and the parser's error only.</item>
/// <item><c>POST /explain</c> (Viewers, data sharing on): one event or trace, read with the caller's access, redacted
/// with the current redaction rules and shortened, then explained; audited.</item>
/// <item><c>GET</c>/<c>PUT /settings</c> (Admins): the endpoint; the API key is write-only. A save from an older
/// <c>version</c>, or racing another, is 409.</item>
/// </list>
/// Off, the use endpoints are 404 (<c>assistant_off</c>); explaining with data sharing off is 403 (<c>data_sharing_off</c>).
/// Each user gets <c>Assistant:RequestsPerHour</c> requests (429 past it); the endpoint failing is 502, timing out 504.
/// </summary>
public static class AssistantEndpoints
{
    public const string OffCode = "assistant_off";
    public const string DataSharingOffCode = "data_sharing_off";
    public const string RateLimitedCode = "assistant_rate_limited";

    private static readonly AuditTarget SettingsTarget = new(AuditTargets.Settings, "assistant", "Assistant");

    public static IHostApplicationBuilder AddAssistant(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<AssistantOptions>()
            .BindConfiguration(AssistantOptions.SectionName)
            .Validate(
                o => o.Timeout > TimeSpan.Zero && o.MaxOutputTokens is > 0 and <= AssistantOptions.MaxOutputTokensLimit && o.RequestsPerHour >= 0
                    && o.MaxExplainCharacters >= 1000 && o.MaxPropertyNames >= 0,
                $"Assistant: Timeout must be positive, MaxOutputTokens 1 to {AssistantOptions.MaxOutputTokensLimit}, RequestsPerHour 0 or more, MaxExplainCharacters at least 1000, MaxPropertyNames 0 or more.")
            .Validate(ValidNetworks, "Assistant: AllowedNetworks and DeniedNetworks must be CIDRs such as 10.1.0.0/16.")
            .ValidateOnStart();
        builder.Services.AddSingleton<AssistantClient>();
        builder.Services.AddSingleton<AssistantRateLimit>();
        return builder;
    }

    public static RouteGroupBuilder MapAssistantEndpoints(this RouteGroupBuilder api)
    {
        var assistant = api.MapGroup("/assistant");
        assistant.MapGet("", Status).WithName("GetAssistant").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
        assistant.MapPost("/query", Ask).WithName("AskAssistant").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.Scoped);
        assistant.MapPost("/explain-query", ExplainQuery).WithName("ExplainQueryError").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
        assistant.MapPost("/explain", Explain).WithName("ExplainWithAssistant").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.Scoped);
        assistant.MapGet("/settings", GetSettings).WithName("GetAssistantSettings").RequireAuthorization(UserAuthentication.AdminPolicy);
        assistant.MapPut("/settings", SaveSettings).WithName("SaveAssistantSettings").RequireAuthorization(UserAuthentication.AdminPolicy);
        return api;
    }

    private static async Task<IResult> Status(MetadataDbContext db, CancellationToken cancellationToken)
    {
        var settings = await LoadAsync(db, cancellationToken);
        var on = IsOn(settings);
        return TypedResults.Ok(new AssistantStatusDto(on, on && settings.DataSharing));
    }

    private static async Task<IResult> Ask(
        AskRequest request, HttpContext http, MetadataDbContext db, AssistantClient client, AssistantRateLimit limit,
        PropertyCatalogCache properties, RequestAccessScope access, IOptions<AssistantOptions> options, CancellationToken cancellationToken)
    {
        var settings = await LoadAsync(db, cancellationToken);
        if (!IsOn(settings))
        {
            return Off();
        }

        var question = request.Question?.Trim() ?? "";
        var errors = new Dictionary<string, string[]>();
        if (question.Length is 0 or > AssistantPrompts.MaxQuestionLength)
        {
            errors["question"] = [$"Ask a question of 1–{AssistantPrompts.MaxQuestionLength} characters."];
        }

        if (ParseTarget(request.Target) is not { } spans)
        {
            errors["target"] = ["Target must be events or spans."];
            spans = false;
        }

        var current = request.Query?.Trim();
        if (current is { Length: > TqlParser.MaxLength })
        {
            errors["query"] = [$"The current query can be at most {TqlParser.MaxLength} characters."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (limit.TryAcquire(http.User) is { } limited)
        {
            return limited;
        }

        var computed = spans ? null : await db.LoadComputedFieldsAsync(cancellationToken);
        var names = spans ? [] : await PropertyNamesAsync(properties, access, options.Value.MaxPropertyNames, cancellationToken);
        (string Query, string Error)? previous = null;

        // Both attempts (and their retries) share one Assistant:Timeout.
        var deadline = client.StartDeadline();
        try
        {
            // One retry: the parser's error usually tells the model exactly what to fix.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var user = AssistantPrompts.QueryUser(question, spans, current, names, computed?.Names ?? [], previous);
                var answer = await client.CompleteAsync(
                    settings, new AssistantPrompt(AssistantPrompts.QuerySystem, user, AssistantPrompts.QuerySchema(), AssistantPrompts.QueryEffort), deadline, cancellationToken);
                var (query, explanation) = AssistantPrompts.ParseQueryAnswer(answer);
                if (query is null)
                {
                    previous = (answer.Length > 500 ? answer[..500] : answer, "The answer wasn't a JSON object with a query.");
                    continue;
                }

                if (Check(query, spans, computed, spans ? null : await db.LoadLookupColumnsAsync([query], cancellationToken)) is not { } error)
                {
                    return TypedResults.Ok(new AskResponse(query, explanation));
                }

                previous = (query, error);
            }
        }
        catch (AssistantException ex)
        {
            return Failed(ex);
        }

        return TypedResults.Problem(
            statusCode: StatusCodes.Status422UnprocessableEntity,
            title: "The assistant couldn't write a valid query for this. Try rephrasing the question.",
            extensions: new Dictionary<string, object?> { ["query"] = previous?.Query, ["error"] = previous?.Error });
    }

    private static async Task<IResult> ExplainQuery(
        ExplainQueryRequest request, HttpContext http, MetadataDbContext db, AssistantClient client, AssistantRateLimit limit, CancellationToken cancellationToken)
    {
        var settings = await LoadAsync(db, cancellationToken);
        if (!IsOn(settings))
        {
            return Off();
        }

        var query = request.Query ?? "";
        if (ParseTarget(request.Target) is not { } spans)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["target"] = ["Target must be events or spans."] });
        }

        if (query.Trim().Length == 0 || query.Length > TqlParser.MaxLength)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["query"] = [$"Send a query of 1–{TqlParser.MaxLength} characters."] });
        }

        // The error is the server's own, not the caller's text.
        var computed = spans ? null : await db.LoadComputedFieldsAsync(cancellationToken);
        if (Check(query, spans, computed, spans ? null : await db.LoadLookupColumnsAsync([query], cancellationToken)) is not { } error)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["query"] = ["This query has no error to explain."] });
        }

        if (limit.TryAcquire(http.User) is { } limited)
        {
            return limited;
        }

        try
        {
            var answer = await client.CompleteAsync(settings, new AssistantPrompt(AssistantPrompts.ErrorSystem, AssistantPrompts.ErrorUser(query, error, spans), Effort: AssistantPrompts.QueryEffort), cancellationToken);
            return TypedResults.Ok(new ExplanationDto(answer));
        }
        catch (AssistantException ex)
        {
            return Failed(ex);
        }
    }

    private static async Task<IResult> Explain(
        ExplainRequest request, HttpContext http, MetadataDbContext db, AssistantClient client, AssistantRateLimit limit,
        IEventQuery events, ITraceQuery traces, PinService pins, IngestRedaction redaction, IAuditLog audit,
        IOptions<AssistantOptions> options, IOptions<QueryLimitOptions> limits, CancellationToken cancellationToken)
    {
        var settings = await LoadAsync(db, cancellationToken);
        if (!IsOn(settings))
        {
            return Off();
        }

        if (!settings.DataSharing)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Sending events and traces to the assistant is off. An Admin can turn on data sharing in Settings › Assistant.",
                extensions: new Dictionary<string, object?> { ["code"] = DataSharingOffCode });
        }

        Guid? eventId = null;
        string? traceId = null;
        if (request.EventId is not null && request.TraceId is null && Guid.TryParse(request.EventId, out var id))
        {
            eventId = id;
        }
        else if (request.TraceId is not null && request.EventId is null && TraceEndpoints.IsTraceId(request.TraceId))
        {
            traceId = request.TraceId.ToLowerInvariant();
        }
        else
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["id"] = ["Send eventId (a UUID) or traceId (32 hexadecimal digits), not both."],
            });
        }

        // Read with the caller's access (this endpoint's policy is the read policy's user half), under Query:Timeout.
        var max = options.Value.MaxExplainCharacters;
        var redactor = await redaction.GetAsync(null, cancellationToken);
        string document;
        AuditTarget target;
        try
        {
            if (eventId is { } guid)
            {
                var found = await QueryTimeout.RunAsync(
                    limits.Value.Timeout,
                    async ct => await pins.GetEventAsync(guid, ct) ?? await EventEndpoints.FindAsync(events, guid, ct),
                    cancellationToken);
                if (found is null)
                {
                    return TypedResults.NotFound();
                }

                document = AssistantPrompts.EventDocument(redactor.Apply([found])[0], max);
                target = new AuditTarget(AuditTargets.Event, guid.ToString(), null);
            }
            else
            {
                var cap = limits.Value.CapRows(ITraceQuery.MaxSpans);
                var spans = await QueryTimeout.RunAsync(limits.Value.Timeout, ct => traces.GetTraceAsync(traceId!, cap + 1, ct), cancellationToken);
                if (spans.Count == 0)
                {
                    return TypedResults.NotFound();
                }

                var read = spans.Count > cap ? spans.Take(cap).ToList() : spans;
                document = AssistantPrompts.TraceDocument(traceId!, redactor.Apply(read), spans.Count > cap, max);
                target = new AuditTarget(AuditTargets.Trace, traceId!, null);
            }
        }
        catch (QueryTimeoutException ex)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Query timed out",
                detail: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = QueryLimits.TimeoutCode });
        }

        // Counted only once there is something to send: a missing event or trace doesn't use up a request.
        if (limit.TryAcquire(http.User) is { } limited)
        {
            return limited;
        }

        var host = AssistantClient.EndpointOf(settings).Host;
        var details = string.Create(CultureInfo.InvariantCulture, $"Sent {document.Length} characters (redacted) to {host}");
        // Recorded whatever happens, the caller leaving included (CancellationToken.None): the data was sent, or may have been.
        string answer;
        try
        {
            answer = await client.CompleteAsync(settings, new AssistantPrompt(AssistantPrompts.ExplainSystem, document, Effort: AssistantPrompts.ExplainEffort, Cache: false), cancellationToken);
        }
        catch (AssistantException ex)
        {
            await audit.RecordAsync(AuditActions.AssistantExplain, target, details, AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            return Failed(ex);
        }
        catch (OperationCanceledException)
        {
            await audit.RecordAsync(AuditActions.AssistantExplain, target, details, AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            throw;
        }

        await audit.RecordAsync(AuditActions.AssistantExplain, target, details, cancellationToken: CancellationToken.None);
        return TypedResults.Ok(new ExplanationDto(answer));
    }

    private static async Task<IResult> GetSettings(MetadataDbContext db, CancellationToken cancellationToken) =>
        TypedResults.Ok(ToDto(await LoadAsync(db, cancellationToken)));

    private static async Task<IResult> SaveSettings(
        AssistantSettingsInput input, MetadataDbContext db, AssistantClient client, IAuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        var settings = await db.AssistantSettings.SingleAsync(cancellationToken);
        if (input.Version is { } version && version != settings.Version)
        {
            return Conflict();
        }

        var before = Snapshot.Of(settings);
        var errors = new Dictionary<string, string[]>();

        AssistantProvider? provider = input.Provider?.Trim().ToLowerInvariant() switch
        {
            null => settings.Provider,
            "openai-compatible" => AssistantProvider.OpenAiCompatible,
            "anthropic" => AssistantProvider.Anthropic,
            _ => null,
        };
        if (provider is null)
        {
            errors["provider"] = ["Provider must be openai-compatible or anthropic."];
        }

        var baseUrl = input.BaseUrl is null ? settings.BaseUrl : input.BaseUrl.Trim() is { Length: > 0 } url ? url : null;
        if (baseUrl is not null && client.Validate(baseUrl) is { } urlError)
        {
            errors["baseUrl"] = [urlError];
        }

        var model = input.Model is null ? settings.Model : input.Model.Trim() is { Length: > 0 } m ? m : null;
        if (model is not null && (model.Length > AssistantSettings.MaxModelLength || model.Any(char.IsControl)))
        {
            errors["model"] = [$"Use at most {AssistantSettings.MaxModelLength} characters, without control characters."];
        }

        var apiKey = input.ApiKey is null ? settings.ApiKey : input.ApiKey.Trim() is { Length: > 0 } key ? key : null;
        // It goes in a header as is: printable ASCII only, no spaces.
        if (apiKey is not null && (apiKey.Length > AssistantSettings.MaxApiKeyLength || apiKey.Any(c => c is < '!' or > '~')))
        {
            errors["apiKey"] = [$"Use at most {AssistantSettings.MaxApiKeyLength} characters: letters, digits and ASCII punctuation, without spaces."];
        }

        // A saved key only ever goes where it was entered for: changing the provider, or the scheme, host or port requests go
        // to (a removed URL means the provider's default address), needs it entered again (or removed).
        if (input.ApiKey is null && settings.ApiKey is not null && provider is { } p
            && (p != settings.Provider || Origin(p, baseUrl) != Origin(settings.Provider, settings.BaseUrl)))
        {
            errors["apiKey"] = ["Enter the API key again for the new address or provider, or clear it."];
        }

        var enabled = input.Enabled ?? settings.Enabled;
        if (enabled && provider == AssistantProvider.OpenAiCompatible)
        {
            if (baseUrl is null)
            {
                errors.TryAdd("baseUrl", ["Enter the endpoint's base URL, such as http://models:8000/v1."]);
            }

            if (model is null)
            {
                errors.TryAdd("model", ["Enter the model name the endpoint serves."]);
            }
        }

        if (enabled && provider == AssistantProvider.Anthropic && apiKey is null)
        {
            errors.TryAdd("apiKey", ["Enter an API key."]);
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        settings.Provider = provider!.Value;
        settings.BaseUrl = baseUrl;
        settings.Model = model;
        settings.ApiKey = apiKey;
        settings.Enabled = enabled;
        settings.DataSharing = input.DataSharing ?? settings.DataSharing;
        settings.UpdatedAt = time.GetUtcNow();

        // Saved only where the version is still the one read above: two Admins saving at once can't mix their changes
        // (a new URL with the old key, say).
        settings.Version++;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }

        await audit.RecordAsync(AuditActions.AssistantUpdate, SettingsTarget, Changes(before, Snapshot.Of(settings)), cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(settings));
    }

    private static IResult Conflict() => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "The assistant settings were saved elsewhere since you opened them. Reload them, then make your changes again.");

    /// <summary>Whether a query parses where it would run; null if it does, else the parser's message (with where).</summary>
    internal static string? Check(string query, bool spans, ComputedFields? computed, QueryLookups? lookups = null)
    {
        try
        {
            if (spans)
            {
                _ = TqlParser.Parse(query, TqlTarget.Spans);
            }
            else if (TqlParser.IsMetric(query))
            {
                return "Metric queries run on the Metrics page, not here; write a filter or a select query.";
            }
            else if (TqlParser.IsAggregate(query))
            {
                _ = TqlParser.ParseAggregate(query, computed, lookups: lookups);
            }
            else
            {
                _ = TqlParser.Parse(query, TqlTarget.Events, computed);
            }

            return null;
        }
        catch (TqlException ex)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ex.Message} (at character {ex.Span.Start + 1})");
        }
    }

    private static async Task<IReadOnlyList<string>> PropertyNamesAsync(
        PropertyCatalogCache properties, RequestAccessScope access, int max, CancellationToken cancellationToken)
    {
        if (max == 0)
        {
            return [];
        }

        try
        {
            return AssistantPrompts.PropertyNames(await properties.GetAsync(await access.GetAsync(cancellationToken), cancellationToken), max);
        }
        catch (Exception ex) when (ex is QueryTimeoutException or InvalidOperationException or IOException)
        {
            // Names help, but a question can be answered without them.
            return [];
        }
    }

    private static bool? ParseTarget(string? target) => target?.Trim().ToLowerInvariant() switch
    {
        null or "" or "events" => false,
        "spans" => true,
        _ => null,
    };

    private static Task<AssistantSettings> LoadAsync(MetadataDbContext db, CancellationToken cancellationToken) =>
        db.AssistantSettings.AsNoTracking().SingleAsync(cancellationToken);

    /// <summary>On, with what a request needs (a saved endpoint can be incomplete only while off).</summary>
    private static bool IsOn(AssistantSettings settings) =>
        settings.Enabled && (settings.Provider == AssistantProvider.Anthropic
            ? settings.ApiKey is not null
            : settings.BaseUrl is not null && settings.Model is not null);

    private static IResult Off() => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "The assistant is off. An Admin can set it up in Settings › Assistant.",
        extensions: new Dictionary<string, object?> { ["code"] = OffCode });

    private static IResult Failed(AssistantException ex) => TypedResults.Problem(statusCode: ex.Status, title: ex.Message);

    /// <summary>The scheme, host and port requests go to (the provider's default address when no URL is set); "" for none.</summary>
    internal static string Origin(AssistantProvider provider, string? baseUrl) =>
        Uri.TryCreate(AssistantClient.BaseUrlOf(provider, baseUrl), UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
            : "";

    private static string ProviderName(AssistantProvider provider) =>
        provider == AssistantProvider.Anthropic ? "anthropic" : "openai-compatible";

    private static AssistantSettingsDto ToDto(AssistantSettings s) => new(
        s.Enabled,
        ProviderName(s.Provider),
        s.BaseUrl,
        s.Model,
        s.ApiKey is not null,
        s.DataSharing,
        AssistantClient.DefaultAnthropicModel,
        AssistantClient.AnthropicBaseUrl,
        s.UpdatedAt,
        s.Version);

    // The URL can hold a token in its path, so only its host is recorded; the key never is.
    private static string Changes(Snapshot before, Snapshot after)
    {
        var parts = new List<string>();
        if (before.Enabled != after.Enabled)
        {
            parts.Add(after.Enabled ? "Turned on" : "Turned off");
        }

        if (before.Provider != after.Provider)
        {
            parts.Add($"Provider: {ProviderName(after.Provider)}");
        }

        if (before.Url != after.Url)
        {
            parts.Add(after.Url is null ? "URL removed" : $"URL: {(Uri.TryCreate(after.Url, UriKind.Absolute, out var uri) ? uri.Host : "changed")}");
        }

        if (before.Model != after.Model)
        {
            parts.Add($"Model: {after.Model ?? "default"}");
        }

        if (before.ApiKey != after.ApiKey)
        {
            parts.Add(after.ApiKey is null ? "API key removed" : before.ApiKey is null ? "API key set" : "API key changed");
        }

        if (before.DataSharing != after.DataSharing)
        {
            parts.Add(after.DataSharing ? "Data sharing on" : "Data sharing off");
        }

        return parts.Count == 0 ? "No change" : string.Join("; ", parts);
    }

    private static bool ValidNetworks(AssistantOptions options)
    {
        try
        {
            AssistantClient.Policy(options);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private sealed record Snapshot(bool Enabled, AssistantProvider Provider, string? Url, string? Model, string? ApiKey, bool DataSharing)
    {
        public static Snapshot Of(AssistantSettings s) => new(s.Enabled, s.Provider, s.BaseUrl, s.Model, s.ApiKey, s.DataSharing);
    }

    /// <param name="Enabled">On, with a complete endpoint.</param>
    /// <param name="DataSharing">Events and traces can be explained (they are sent to the endpoint).</param>
    public sealed record AssistantStatusDto(bool Enabled, bool DataSharing);

    /// <param name="Question">What to find, in plain language (at most 2000 characters).</param>
    /// <param name="Target"><c>events</c> (default: a filter or a select query) or <c>spans</c> (a span filter).</param>
    /// <param name="Query">The query in the box, for context (optional).</param>
    public sealed record AskRequest(string? Question, string? Target, string? Query);

    /// <param name="Query">A query that parses, to show the user; never run by the server.</param>
    public sealed record AskResponse(string Query, string? Explanation);

    public sealed record ExplainQueryRequest(string? Query, string? Target);

    /// <summary>One of <see cref="EventId"/> and <see cref="TraceId"/>.</summary>
    public sealed record ExplainRequest(string? EventId, string? TraceId);

    public sealed record ExplanationDto(string Explanation);

    /// <param name="HasApiKey">Whether an API key is saved (it is never returned).</param>
    public sealed record AssistantSettingsDto(
        bool Enabled,
        string Provider,
        string? BaseUrl,
        string? Model,
        bool HasApiKey,
        bool DataSharing,
        string DefaultAnthropicModel,
        string DefaultAnthropicBaseUrl,
        DateTimeOffset? UpdatedAt,
        int Version);

    /// <param name="Provider"><c>openai-compatible</c> or <c>anthropic</c>.</param>
    /// <param name="BaseUrl">Empty removes it.</param>
    /// <param name="Model">Empty removes it (Anthropic then uses its default).</param>
    /// <param name="ApiKey">Null (or left out) keeps the saved key; empty removes it.</param>
    /// <param name="Version">The version the edit started from: a newer save refuses it (409). Null skips the check.</param>
    public sealed record AssistantSettingsInput(string? Provider, string? BaseUrl, string? Model, string? ApiKey, bool? Enabled, bool? DataSharing, int? Version = null);
}

/// <summary>
/// <c>Assistant:RequestsPerHour</c> per user (fixed one-hour windows), so the assistant can't be used to run up the
/// endpoint's bill. Users are told apart by id; while sign-in is off, everyone shares one allowance.
/// </summary>
public sealed class AssistantRateLimit : IDisposable
{
    private readonly PartitionedRateLimiter<string>? _limiter;

    public AssistantRateLimit(IOptions<AssistantOptions> options)
    {
        var perHour = options.Value.RequestsPerHour;
        if (perHour > 0)
        {
            _limiter = PartitionedRateLimiter.Create<string, string>(user => RateLimitPartition.GetFixedWindowLimiter(
                user, _ => new FixedWindowRateLimiterOptions { PermitLimit = perHour, Window = TimeSpan.FromHours(1), QueueLimit = 0, AutoReplenishment = true }));
        }
    }

    /// <summary>Null if <paramref name="user"/> may make another request now (it is counted), else the 429 to send.</summary>
    public IResult? TryAcquire(ClaimsPrincipal user)
    {
        if (_limiter is null)
        {
            return null;
        }

        using var lease = _limiter.AttemptAcquire(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.Identity?.Name ?? "");
        if (lease.IsAcquired)
        {
            return null;
        }

        var retry = lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : TimeSpan.FromHours(1);
        return TypedResults.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "You've reached the assistant's hourly limit. Try again later.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = AssistantEndpoints.RateLimitedCode,
                ["retryAfter"] = (int)Math.Ceiling(retry.TotalSeconds),
            });
    }

    public void Dispose() => _limiter?.Dispose();
}
