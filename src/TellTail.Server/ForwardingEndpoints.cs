using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Forwarding;

namespace TellTail.Server;

/// <summary>
/// Forwarding outputs (Admins): <c>/api/forwarding/outputs</c>. The API key is write-only: responses say whether one is set,
/// an update without one keeps it and an empty one removes it. Each output's status is this node's (see
/// <see cref="EventForwarder"/>).
/// </summary>
public static partial class ForwardingEndpoints
{
    /// <summary>Most outputs a server has: each has its own queue and sender on every node.</summary>
    public const int MaxOutputs = 20;

    public const string OtlpKind = "otlp";
    public const string ClefKind = "clef";

    /// <summary>The path a URL without one gets: OTLP/HTTP's logs path, or TellTail's CLEF ingest endpoint.</summary>
    public static string DefaultPath(ForwardingKind kind) => kind == ForwardingKind.Otlp ? "/v1/logs" : "/ingest/clef";

    /// <summary>Headers HTTP itself sets, which an API key can't go in.</summary>
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Type", "Content-Length", "Content-Encoding", "Transfer-Encoding", "Connection", "Keep-Alive",
        "Proxy-Connection", "Upgrade", "Expect", "TE", "Trailer", "User-Agent", "Cookie",
    };

    public static RouteGroupBuilder MapForwardingEndpoints(this RouteGroupBuilder api)
    {
        var outputs = api.MapGroup("/forwarding/outputs").RequireAuthorization(UserAuthentication.AdminPolicy);
        outputs.MapGet("", List).WithName("ListForwardingOutputs");
        outputs.MapPost("", Create).WithName("CreateForwardingOutput");
        outputs.MapPut("/{id:int}", Update).WithName("UpdateForwardingOutput");
        outputs.MapDelete("/{id:int}", Delete).WithName("DeleteForwardingOutput");
        outputs.MapPost("/{id:int}/test", Test).WithName("TestForwardingOutput");
        return api;
    }

    public static string KindName(ForwardingKind kind) => kind == ForwardingKind.Otlp ? OtlpKind : ClefKind;

    private static async Task<IResult> List(MetadataDbContext db, EventForwarder forwarder, CancellationToken cancellationToken)
    {
        var status = forwarder.Status();
        var outputs = (await db.ForwardingOutputs.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .Select(o => ToDto(o, status.GetValueOrDefault(o.Id)))
            .ToList();
        return TypedResults.Ok(new ForwardingDto(forwarder.Enabled, outputs));
    }

    private static async Task<IResult> Create(
        OutputInput request, MetadataDbContext db, EventForwarder forwarder, IAuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.ForwardingOutputs.CountAsync(cancellationToken) >= MaxOutputs)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: $"There can be at most {MaxOutputs} outputs.");
        }

        var now = time.GetUtcNow();
        var output = new ForwardingOutput { Name = "", Url = "", CreatedAt = now, UpdatedAt = now };
        if (await ApplyAsync(request, output, db, cancellationToken) is { } errors)
        {
            return Invalid(errors);
        }

        db.ForwardingOutputs.Add(output);
        if (!await TrySaveAsync(db, cancellationToken))
        {
            return Invalid(NameTaken());
        }

        var details = $"Kind: {KindName(output.Kind)}{(output.Filter is null ? "" : ", filtered")}{(output.ApiKey is null ? "" : ", API key set")}{(output.Enabled ? "" : ", disabled")}";
        await audit.RecordAsync(AuditActions.ForwardingCreate, Target(output), details, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ReloadAsync(forwarder, cancellationToken);
        return TypedResults.Created($"/api/forwarding/outputs/{output.Id}", ToDto(output, forwarder.Status().GetValueOrDefault(output.Id)));
    }

    private static async Task<IResult> Update(
        int id, OutputInput request, MetadataDbContext db, EventForwarder forwarder, IAuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.ForwardingOutputs.FindAsync([id], cancellationToken) is not { } output)
        {
            return TypedResults.NotFound();
        }

        var before = OutputSettings.From(output);
        if (await ApplyAsync(request, output, db, cancellationToken) is { } errors)
        {
            return Invalid(errors);
        }

        output.UpdatedAt = time.GetUtcNow();
        if (!await TrySaveAsync(db, cancellationToken))
        {
            return Invalid(NameTaken());
        }

        await audit.RecordAsync(AuditActions.ForwardingUpdate, Target(output), Changes(before, OutputSettings.From(output)), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ReloadAsync(forwarder, cancellationToken);
        return TypedResults.Ok(ToDto(output, forwarder.Status().GetValueOrDefault(output.Id)));
    }

    /// <summary>Deletes the output; every node deletes its queue for it (this one at once, others at their next refresh).</summary>
    private static async Task<IResult> Delete(int id, MetadataDbContext db, EventForwarder forwarder, IAuditLog audit, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.ForwardingOutputs.FindAsync([id], cancellationToken) is not { } output)
        {
            return TypedResults.NotFound();
        }

        db.ForwardingOutputs.Remove(output);
        await db.SaveChangesAsync(cancellationToken);
        var queued = forwarder.Status().GetValueOrDefault(id)?.QueueEvents ?? 0;
        await audit.RecordAsync(
            AuditActions.ForwardingDelete,
            Target(output),
            queued > 0 ? $"{Count(queued)} still queued on this node discarded" : null,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ReloadAsync(forwarder, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>Sends one made-up event to the output as saved (enabled or not, whatever its filter).</summary>
    private static async Task<IResult> Test(int id, MetadataDbContext db, EventForwarder forwarder, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await db.ForwardingOutputs.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, cancellationToken) is not { } output)
        {
            return TypedResults.NotFound();
        }

        var result = await forwarder.TestAsync(OutputSettings.From(output), cancellationToken);
        var delivered = result.Outcome == SendOutcome.Sent;
        await audit.RecordAsync(
            AuditActions.ForwardingTest,
            Target(output),
            $"Test event: {(delivered ? "sent" : "failed")}",
            delivered ? AuditOutcome.Success : AuditOutcome.Failure,
            cancellationToken: cancellationToken);
        return TypedResults.Ok(new OutputTestDto(delivered, delivered ? null : result.Error));
    }

    /// <summary>Validates <paramref name="input"/> into <paramref name="output"/>; returns the field errors, or null.</summary>
    private static async Task<Dictionary<string, string[]>?> ApplyAsync(
        OutputInput input, ForwardingOutput output, MetadataDbContext db, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var name = input.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > ForwardingOutput.MaxNameLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"Enter a name of 1–{ForwardingOutput.MaxNameLength} characters."];
        }
        else if ((await db.ForwardingOutputs.Where(o => o.Id != output.Id).Select(o => o.Name).ToListAsync(cancellationToken))
            .Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            errors["name"] = NameTaken()["name"];
        }

        ForwardingKind? kind = input.Kind?.Trim().ToLowerInvariant() switch
        {
            OtlpKind => ForwardingKind.Otlp,
            ClefKind => ForwardingKind.Clef,
            _ => null,
        };
        if (kind is null)
        {
            errors["kind"] = ["Choose otlp or clef."];
        }

        var url = NormalizeUrl(input.Url?.Trim() ?? "", kind ?? ForwardingKind.Clef, out var urlError);
        if (urlError is not null)
        {
            errors["url"] = [urlError];
        }

        // Null keeps the saved key; empty removes it.
        var apiKey = input.ApiKey is null ? output.ApiKey : input.ApiKey.Trim() is { Length: > 0 } key ? key : null;
        if (apiKey is not null && (apiKey.Length > ForwardingOutput.MaxApiKeyLength || apiKey.Any(char.IsControl)))
        {
            errors["apiKey"] = [$"Use at most {ForwardingOutput.MaxApiKeyLength} characters, without line breaks or control characters."];
        }

        var header = string.IsNullOrWhiteSpace(input.ApiKeyHeader) ? null : input.ApiKeyHeader.Trim();
        if (header is not null && (header.Length > ForwardingOutput.MaxHeaderLength || !HeaderName().IsMatch(header) || ReservedHeaders.Contains(header)))
        {
            errors["apiKeyHeader"] = [$"Enter an HTTP header name of at most {ForwardingOutput.MaxHeaderLength} characters (such as X-Api-Key), not one HTTP sets itself."];
        }

        var filter = string.IsNullOrWhiteSpace(input.Filter) ? null : input.Filter.Trim();
        if (filter is not null)
        {
            if (filter.Length > ForwardingOutput.MaxFilterLength || filter.Contains('\0'))
            {
                errors["filter"] = [$"Use at most {ForwardingOutput.MaxFilterLength} characters."];
            }
            else if (IngestFilters.Check(filter) is { } filterError)
            {
                errors["filter"] = [filterError];
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        output.Name = name;
        output.Kind = kind!.Value;
        output.Url = url!;
        output.ApiKey = apiKey;
        output.ApiKeyHeader = header;
        output.Filter = filter;
        output.Enabled = input.Enabled ?? output.Enabled;
        return null;
    }

    /// <summary>
    /// The URL as saved: absolute http(s) without credentials or a fragment; with no path, <see cref="DefaultPath"/> for the
    /// kind. Null with <paramref name="error"/> when it can't be.
    /// </summary>
    internal static string? NormalizeUrl(string text, ForwardingKind kind, out string? error)
    {
        error = null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Enter an absolute http:// or https:// URL.";
            return null;
        }

        if (uri.UserInfo.Length > 0)
        {
            error = "Put credentials in the API key, not the URL.";
            return null;
        }

        if (uri.Fragment.Length > 0)
        {
            error = "Remove the #fragment: it isn't sent.";
            return null;
        }

        var url = uri.AbsolutePath == "/" && uri.Query.Length == 0 ? new UriBuilder(uri) { Path = DefaultPath(kind) }.Uri.AbsoluteUri : text;
        if (url.Length > ForwardingOutput.MaxUrlLength)
        {
            error = $"Use at most {ForwardingOutput.MaxUrlLength} characters.";
            return null;
        }

        return url;
    }

    private static async Task<bool> TrySaveAsync(MetadataDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // The unique name, taken meanwhile.
            return false;
        }
    }

    private static async Task ReloadAsync(EventForwarder forwarder, CancellationToken cancellationToken)
    {
        try
        {
            await forwarder.ReloadAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Saved: the next refresh picks it up (and logs why this one failed).
        }
    }

    private static Dictionary<string, string[]> NameTaken() => new() { ["name"] = ["Another output has this name."] };

    private static IResult Invalid(IReadOnlyDictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(errors, title: "Invalid output");

    private static AuditTarget Target(ForwardingOutput output) =>
        new(AuditTargets.ForwardingOutput, output.Id.ToString(CultureInfo.InvariantCulture), output.Name);

    private static string Count(long events) => events == 1 ? "1 event" : $"{events} events";

    /// <summary>Names of the changed settings, never their values (the URL, key and filter can hold credentials and data).</summary>
    private static string Changes(OutputSettings before, OutputSettings after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("name", before.Name != after.Name),
            ("kind", before.Kind != after.Kind),
            ("URL", before.Url != after.Url),
            ("API key", before.ApiKey != after.ApiKey),
            ("API key header", before.ApiKeyHeader != after.ApiKeyHeader),
            ("filter", before.Filter != after.Filter),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        var parts = new List<string>();
        if (changed.Count > 0)
        {
            parts.Add($"Changed {string.Join(", ", changed)}");
        }

        if (before.Enabled != after.Enabled)
        {
            parts.Add(after.Enabled ? "Enabled" : "Disabled");
        }

        return parts.Count == 0 ? "No change" : string.Join("; ", parts);
    }

    private static OutputDto ToDto(ForwardingOutput output, OutputStatus? status) => new(
        output.Id,
        output.Name,
        KindName(output.Kind),
        output.Url,
        output.ApiKey is not null,
        output.ApiKeyHeader,
        output.Filter,
        output.Enabled,
        output.CreatedAt,
        output.UpdatedAt,
        status);

    // RFC 9110 token characters.
    [GeneratedRegex("^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")]
    private static partial Regex HeaderName();

    /// <param name="Kind"><c>otlp</c> (OTLP/HTTP protobuf) or <c>clef</c> (newline-delimited CLEF).</param>
    /// <param name="Url">An absolute http(s) URL; with no path, <c>/v1/logs</c> (otlp) or <c>/ingest/clef</c> (clef) is added.</param>
    /// <param name="ApiKey">Null (or left out) keeps the saved key; empty removes it.</param>
    /// <param name="ApiKeyHeader">The header the key goes in; null: <c>Authorization: Bearer &lt;key&gt;</c>.</param>
    /// <param name="Filter">A TQL filter; only matching events are forwarded. Null or empty: every event.</param>
    /// <param name="Enabled">Null: enabled for a new output, unchanged for an update.</param>
    public sealed record OutputInput(string? Name, string? Kind, string? Url, string? ApiKey, string? ApiKeyHeader, string? Filter, bool? Enabled);

    /// <param name="HasApiKey">Whether an API key is saved (it is never returned).</param>
    /// <param name="Status">This node's queue and deliveries; null when this node doesn't forward.</param>
    public sealed record OutputDto(
        int Id,
        string Name,
        string Kind,
        string Url,
        bool HasApiKey,
        string? ApiKeyHeader,
        string? Filter,
        bool Enabled,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        OutputStatus? Status);

    /// <param name="Enabled">Whether this node forwards (<c>Forwarding:Enabled</c>).</param>
    public sealed record ForwardingDto(bool Enabled, IReadOnlyList<OutputDto> Outputs);

    /// <param name="Error">Why it failed: a status line or network error.</param>
    public sealed record OutputTestDto(bool Delivered, string? Error);
}
