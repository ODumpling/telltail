using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;
using TellTail.Core.Redaction;
using TellTail.Data;
using TellTail.Data.ApiKeys;
using TellTail.Data.Audit;
using TellTail.Data.LookupTables;
using TellTail.Data.Pipelines;
using TellTail.Ingest;
using TellTail.Ingest.Pipelines;
using TellTail.Ingest.Redaction;

namespace TellTail.Server;

/// <summary>
/// Parsing pipelines (Admins): the global pipeline at <c>/api/pipelines</c> (get, replace), one API key's own pipeline at
/// <c>PUT /api/apikeys/{id}/pipeline</c> (returned with the key by <c>GET /api/apikeys</c>), the built-in named patterns at
/// <c>GET /api/pipelines/patterns</c>, and <c>POST /api/pipelines/test</c>, which runs a draft pipeline on a sample event
/// without saving it. See <see cref="ParsingPipelines"/>.
/// </summary>
public static class PipelineEndpoints
{
    /// <summary>Longest sample line the test takes.</summary>
    public const int MaxTestLineLength = 64 * 1024;

    /// <summary>Longest <c>raw</c> processor a test takes.</summary>
    private const int MaxRawLength = 64 * 1024;

    private static readonly AuditTarget PipelineTarget = new(AuditTargets.Settings, "pipeline", "Parsing pipeline");

    private static readonly string[] Types =
    [
        ExtractProcessor.TypeName, SplitProcessor.TypeName, JsonParseProcessor.TypeName, KeyValueProcessor.TypeName, RenameProcessor.TypeName,
        RemoveProcessor.TypeName, SetProcessor.TypeName, TimestampProcessor.TypeName, LevelProcessor.TypeName, GeoIpProcessor.TypeName,
        UserAgentProcessor.TypeName, LookupProcessor.TypeName,
    ];

    public static RouteGroupBuilder MapPipelineEndpoints(this RouteGroupBuilder api)
    {
        var pipelines = api.MapGroup("/pipelines").RequireAuthorization(UserAuthentication.AdminPolicy);
        pipelines.MapGet("", Get).WithName("GetPipeline");
        pipelines.MapPut("", Save).WithName("SavePipeline");
        pipelines.MapGet("/patterns", Patterns).WithName("GetPipelinePatterns");
        pipelines.MapPost("/test", Test).WithName("TestPipeline");
        api.MapPut("/apikeys/{id:int}/pipeline", SaveKeyPipeline).WithName("SaveApiKeyPipeline")
            .RequireAuthorization(UserAuthentication.AdminPolicy);
        return api;
    }

    private static async Task<IResult> Get(PipelineService service, CancellationToken cancellationToken) =>
        TypedResults.Ok(new PipelineDto(ToDto(await service.GetGlobalAsync(cancellationToken))));

    private static async Task<IResult> Save(
        PipelineRequest request,
        PipelineService service,
        ParsingPipelines pipelines,
        IngestRedaction redaction,
        PipelineEnrichment enrichment,
        LookupTableCache lookupTables,
        MetadataDbContext db,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        // From reading the tables to the commit, no table its lookups use can be deleted or replaced without their columns.
        await using var locked = await db.LockLookupTablesAsync(cancellationToken);
        var saved = await service.GetGlobalAsync(cancellationToken);
        var tables = await enrichment.TablesAsync(cancellationToken);
        if (Parse(request.Processors, Pipeline.MaxGlobalProcessors, saved, tables, out var processors, out var warnings) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var redactor = await redaction.GetAsync(null, cancellationToken);
        SecretWarnings(processors, redactor, warnings, await service.GetKeysWithPipelinesAsync(cancellationToken));
        await enrichment.WarnAsync(processors, redactor, tables, warnings, cancellationToken);

        // The tables its lookups use are held and indexed before it can run here (a batch may read it once committed),
        // and what the pipeline it replaces uses is kept for the batches still running that one.
        await lookupTables.PrepareAsync(processors.OfType<LookupProcessor>(), cancellationToken);
        var before = await service.SaveGlobalAsync(processors, cancellationToken);
        await audit.RecordAsync(AuditActions.PipelineUpdate, PipelineTarget, Changes(before, processors), cancellationToken: cancellationToken);
        await locked.CommitAsync(cancellationToken);
        await RefreshTablesAsync(lookupTables, cancellationToken);
        pipelines.Invalidate();
        return TypedResults.Ok(new PipelineDto(ToDto(processors), warnings));
    }

    private static async Task<IResult> SaveKeyPipeline(
        int id,
        PipelineRequest request,
        PipelineService service,
        IngestRedaction redaction,
        PipelineEnrichment enrichment,
        LookupTableCache lookupTables,
        MetadataDbContext db,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        await using var locked = await db.LockLookupTablesAsync(cancellationToken);
        if (await service.FindKeyAsync(id, cancellationToken) is not { } found)
        {
            return TypedResults.NotFound();
        }

        if (Ineligible(found) is { } conflict)
        {
            return conflict;
        }

        var tables = await enrichment.TablesAsync(cancellationToken);
        if (Parse(request.Processors, Pipeline.MaxKeyProcessors, found.Pipeline, tables, out var processors, out var warnings) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var redactor = await redaction.GetAsync(found, cancellationToken);
        SecretWarnings(processors, redactor, warnings);
        await enrichment.WarnAsync(processors, redactor, tables, warnings, cancellationToken);
        await lookupTables.PrepareAsync(processors.OfType<LookupProcessor>(), cancellationToken);
        if (await service.SaveKeyPipelineAsync(id, processors, cancellationToken) is not var (key, before))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            AuditActions.ApiKeyPipelineUpdate,
            new AuditTarget(AuditTargets.ApiKey, key.Id.ToString(CultureInfo.InvariantCulture), key.Title),
            Changes(before, processors),
            cancellationToken: cancellationToken);
        await locked.CommitAsync(cancellationToken);
        await RefreshTablesAsync(lookupTables, cancellationToken);
        return TypedResults.Ok(new PipelineDto(ToDto(processors), warnings));
    }

    /// <summary>
    /// Brings the lookup tables held here up to date after a save (what it uses was read and indexed before it committed,
    /// <see cref="LookupTableCache.PrepareAsync"/>; this records it as used). Saved already: a store that fails now leaves
    /// it to the next refresh.
    /// </summary>
    private static async Task RefreshTablesAsync(LookupTableCache lookupTables, CancellationToken cancellationToken)
    {
        lookupTables.Invalidate();
        await lookupTables.RefreshAsync(CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>A key whose events are never ingested (revoked, or without the ingest permission) can't have a pipeline: 409.</summary>
    private static IResult? Ineligible(ApiKey key) =>
        key.IsRevoked
            ? TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "This key is revoked: it sends no events, so its pipeline would never run.")
            : !key.Permissions.HasFlag(ApiKeyPermissions.Ingest)
                ? TypedResults.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "This key can't send events (it doesn't have the ingest permission), so its pipeline would never run.")
                : null;

    private static IResult Patterns() =>
        TypedResults.Ok(NamedPatterns.All.Values.Select(p => new NamedPatternDto(p.Name, p.Expression, p.Number ? "number" : "string", p.Description)));

    /// <summary>
    /// Runs the request's processors (unsaved) on its <c>event</c> (a JSON object: CLEF when it has <c>@t</c>, else as
    /// JSON ingest takes it) or <c>line</c> (plain text, the message); with <c>scope: "key"</c> the saved global pipeline runs
    /// first, as for a key's events, and <c>keyId</c> (optional) picks the key whose redaction rules the warnings use.
    /// </summary>
    private static async Task<IResult> Test(
        PipelineTestRequest request,
        ParsingPipelines pipelines,
        PipelineService service,
        IngestRedaction redaction,
        PipelineEnrichment enrichment,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var asKey = request.Scope?.ToLowerInvariant() switch
        {
            null or "" or "global" => false,
            "key" => true,
            _ => (bool?)null,
        };
        var tables = await enrichment.TablesAsync(cancellationToken);
        var errors = Parse(request.Processors, asKey == true ? Pipeline.MaxKeyProcessors : Pipeline.MaxGlobalProcessors, null, tables, out var processors, out var warnings)
            ?? new Dictionary<string, string[]>();
        if (asKey is null)
        {
            errors["scope"] = ["Scope must be global or key."];
        }

        ApiKey? key = null;
        if (request.KeyId is { } keyId)
        {
            key = asKey == true ? await service.FindKeyAsync(keyId, cancellationToken) : null;
            if (key is null)
            {
                errors["keyId"] = [asKey == true ? "There is no such API key." : "A key is only given with scope key."];
            }
        }

        LogEvent? input = null;
        var now = time.GetUtcNow();
        if ((request.Event is null) == (request.Line is null))
        {
            errors["event"] = ["Send an event or a line (one of them)."];
        }
        else if (request.Line is { } line)
        {
            if (line.Length == 0 || line.Length > MaxTestLineLength || line.Contains('\0'))
            {
                errors["line"] = [$"A line of 1–{MaxTestLineLength} characters (no NUL) is required."];
            }
            else
            {
                input = EventNormalizer.NormalizeJson(JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["message"] = line }), now);
            }
        }
        else if (request.Event is { } json)
        {
            try
            {
                input = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("@t", out _)
                    ? EventNormalizer.NormalizeClef(json, now)
                    : EventNormalizer.NormalizeJson(json, now);
            }
            catch (InvalidEventException ex)
            {
                errors["event"] = [ex.Message];
            }
        }

        if (errors.Count > 0 || input is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var redactor = await redaction.GetAsync(key, cancellationToken);
        SecretWarnings(processors, redactor, warnings, asKey == true ? null : await service.GetKeysWithPipelinesAsync(cancellationToken));
        await enrichment.WarnAsync(processors, redactor, tables, warnings, cancellationToken);
        var (output, steps) = await pipelines.TestAsync(input, processors, asKey == true, cancellationToken);
        return TypedResults.Ok(new PipelineTestResult(
            input,
            output,
            [.. steps.Select(s => new StepDto(
                s.Pipeline, s.Index, s.Type, OutcomeName(s.Outcome), s.Error, [.. s.Changes.Select(c => new ChangeDto(c.Field, c.Before, c.After))]))],
            warnings));
    }

    private static string OutcomeName(StepOutcome outcome) => outcome switch
    {
        StepOutcome.Skipped => "skipped",
        StepOutcome.NothingToDo => "nothing",
        StepOutcome.Applied => "applied",
        _ => "failed",
    };

    /// <summary>
    /// Validates the processors; returns the field errors (keyed <c>processors</c> or <c>processors[i].setting</c>), or null.
    /// A processor sent with <c>raw</c> (one this server can't read, as <c>GET</c> returns it) is kept as it is when it is
    /// one of <paramref name="saved"/>'s, each saved one matching once (or, with <paramref name="saved"/> null for a test,
    /// any one, which the test skips), with a warning.
    /// </summary>
    private static Dictionary<string, string[]>? Parse(
        IReadOnlyList<ProcessorDto?>? input,
        int max,
        IReadOnlyList<PipelineProcessor>? saved,
        IReadOnlyDictionary<string, LookupTableInfo> tables,
        out List<PipelineProcessor> processors,
        out Dictionary<string, string[]> warnings)
    {
        processors = [];
        warnings = [];
        var errors = new Dictionary<string, string[]>();
        if (input is null || input.Count > max)
        {
            errors["processors"] = [$"Send a list of at most {max} processors."];
            return errors;
        }

        var unmatched = saved?.OfType<UnknownProcessor>().ToList();
        for (var i = 0; i < input.Count; i++)
        {
            var key = $"processors[{i}]";
            if (input[i] is { Raw: { } raw })
            {
                if (Raw(raw) is not { } sent)
                {
                    errors[$"{key}.type"] = [$"Send raw as GET returns it: the processor as stored, as JSON text of at most {MaxRawLength} characters."];
                }
                else if (unmatched is null)
                {
                    var draft = new UnknownProcessor(raw);
                    processors.Add(draft);
                    warnings[$"{key}.type"] = [$"This server {draft.Reason}: the test skips it."];
                }
                else if (Kept(raw, sent, unmatched) is { } kept)
                {
                    processors.Add(kept);
                    warnings[$"{key}.type"] = [$"This server {kept.Reason}: it is kept as it is, but doesn't run here."];
                }
                else
                {
                    errors[$"{key}.type"] =
                        ["Only a processor already saved in this pipeline can be kept without this server reading it. Remove it, or edit it on a server that knows its type."];
                }

                continue;
            }

            if (input[i] is not { } dto || FromDto(dto) is not { } processor)
            {
                errors[$"{key}.type"] = [$"Type must be one of {string.Join(", ", Types)}."];
                continue;
            }

            if (processor.Condition is { } condition)
            {
                if (condition.Length > Pipeline.MaxConditionLength || condition.Contains('\0'))
                {
                    errors[$"{key}.condition"] = [$"A condition can be at most {Pipeline.MaxConditionLength} characters."];
                    continue;
                }

                if (ParsingPipelines.CheckCondition(condition) is { } error)
                {
                    errors[$"{key}.condition"] = [error];
                    continue;
                }
            }

            try
            {
                _ = PipelineCompiler.Compile(processor);
                if (processor is LookupProcessor lookup && PipelineEnrichment.CheckLookup(lookup, tables) is { } problem)
                {
                    errors[$"{key}.{problem.Setting}"] = [problem.Message];
                    continue;
                }

                processors.Add(processor);
            }
            catch (PipelineConfigException ex)
            {
                errors[$"{key}.{ex.Field}"] = [ex.Message];
            }
        }

        return errors.Count > 0 ? errors : null;
    }

    /// <summary><paramref name="raw"/> read as JSON, or null when it is too long or isn't JSON.</summary>
    private static JsonElement? Raw(string raw)
    {
        if (raw.Length > MaxRawLength)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The saved unreadable processor <paramref name="raw"/> stands for (its text, or failing that the same JSON), taken out
    /// of <paramref name="unmatched"/> so each saved one is kept once.
    /// </summary>
    private static UnknownProcessor? Kept(string raw, JsonElement sent, List<UnknownProcessor> unmatched)
    {
        var index = unmatched.FindIndex(u => u.RawJson == raw);
        if (index < 0)
        {
            index = unmatched.FindIndex(u =>
            {
                using var stored = JsonDocument.Parse(u.RawJson);
                return JsonElement.DeepEquals(stored.RootElement, sent);
            });
        }

        if (index < 0)
        {
            return null;
        }

        var kept = unmatched[index];
        unmatched.RemoveAt(index);
        return kept;
    }

    /// <summary>
    /// Warns (keyed <c>processors[i].to</c> or <c>processors[i].field</c>) of a <c>rename</c> or a <c>set</c> copying from a
    /// field that <paramref name="redactor"/> masks or drops into one it doesn't (an attribute no rule matches, or a built-in:
    /// built-ins are never redacted by name).
    /// </summary>
    /// <remarks>
    /// A rename stores the value unredacted. A copy leaves its source in place, and redaction scrubs the values it masks or
    /// drops out of every text attribute and the message, so the copy is caught while the source is still there (text of
    /// <see cref="Redactor.MinScrubLength"/> or more characters only): the warning says so, unless a later processor renames,
    /// removes or overwrites the source, in this pipeline or (<paramref name="later"/>, for the global pipeline) in a key's,
    /// which leaves the copy unredacted.
    /// </remarks>
    private static void SecretWarnings(
        IReadOnlyList<PipelineProcessor> processors, Redactor redactor, Dictionary<string, string[]> warnings, IReadOnlyList<ApiKey>? later = null)
    {
        for (var i = 0; i < processors.Count; i++)
        {
            var (from, to, setting, copy) = processors[i] switch
            {
                RenameProcessor p => (p.Field.Trim(), p.To.Trim(), "to", false),
                SetProcessor { CopyFrom: { } copyFrom } p => (copyFrom.Trim(), p.Field.Trim(), "field", true),
                _ => ("", "", "", false),
            };
            if (from.Length == 0 || PipelineFields.BuiltIn(from) is not null || redactor.ActionFor(from) is not { } action)
            {
                continue;
            }

            var builtIn = PipelineFields.BuiltIn(to);
            if (builtIn is null && redactor.ActionFor(to) is not null)
            {
                continue;
            }

            var redacts = action == RedactionAction.Drop ? "drops" : "masks";
            var unmatched = builtIn is not null
                ? $"Redaction {redacts} {from}, but built-ins such as {builtIn} are never redacted by name"
                : $"Redaction {redacts} {from}, but no rule matches {to}";
            string message;
            if (!copy)
            {
                message = $"{unmatched}: renaming it there stores its value unredacted.";
            }
            else if (TakenAway(processors.Skip(i + 1), i + 1, from) is { } here)
            {
                message = $"{unmatched}, and processors[{here.Index}] {here.Verb} {from} later: copying it there stores its value unredacted.";
            }
            else if (later?.Select(k => (Key: k, Found: TakenAway(k.Pipeline, 0, from))).FirstOrDefault(k => k.Found is not null) is { Found: { } there } found)
            {
                message = $"{unmatched}, and API key {found.Key.Title}'s pipeline (processors[{there.Index}]) {there.Verb} {from}: "
                    + "copying it there stores its value unredacted on that key's events.";
            }
            else
            {
                message = $"{unmatched}: the copy is only redacted while {from} is kept (a later rename or remove leaves it unredacted), "
                    + $"and only as text of {Redactor.MinScrubLength} or more characters (shorter values and numbers aren't).";
            }

            warnings[$"processors[{i}].{setting}"] = [message];
        }
    }

    /// <summary>The first of <paramref name="processors"/> (numbered from <paramref name="first"/>) that renames, removes or overwrites <paramref name="field"/>.</summary>
    private static (int Index, string Verb)? TakenAway(IEnumerable<PipelineProcessor> processors, int first, string field)
    {
        var index = first;
        foreach (var processor in processors)
        {
            var verb = processor switch
            {
                RenameProcessor p when p.Field.Trim() == field => "renames",
                RemoveProcessor p when p.Fields.Any(f => f?.Trim() == field) => "removes",
                SetProcessor p when p.Field.Trim() == field => "overwrites",
                _ => null,
            };
            if (verb is not null)
            {
                return (index, verb);
            }

            index++;
        }

        return null;
    }

    private static PipelineProcessor? FromDto(ProcessorDto dto)
    {
        PipelineProcessor? processor = dto.Type?.Trim().ToLowerInvariant() switch
        {
            ExtractProcessor.TypeName => new ExtractProcessor { Field = dto.Field ?? PipelineFields.Message, Pattern = dto.Pattern ?? "" },
            SplitProcessor.TypeName => new SplitProcessor
            {
                Field = dto.Field ?? PipelineFields.Message,
                Delimiter = dto.Delimiter ?? "",
                Columns = [.. (dto.Columns ?? []).Select(c => c ?? "")],
                Trim = dto.Trim ?? true,
            },
            JsonParseProcessor.TypeName => new JsonParseProcessor { Field = dto.Field ?? PipelineFields.Message, Target = Blank(dto.Target) },
            KeyValueProcessor.TypeName => new KeyValueProcessor
            {
                Field = dto.Field ?? PipelineFields.Message,
                PairSeparator = dto.PairSeparator ?? "",
                ValueSeparator = dto.ValueSeparator ?? "=",
                Prefix = dto.Prefix ?? "",
            },
            RenameProcessor.TypeName => new RenameProcessor { Field = dto.Field ?? "", To = dto.To ?? "" },
            RemoveProcessor.TypeName => new RemoveProcessor { Fields = [.. (dto.Fields ?? []).Select(f => f ?? "")] },
            SetProcessor.TypeName => new SetProcessor { Field = dto.Field ?? "", Value = dto.Value, CopyFrom = Blank(dto.CopyFrom) },
            TimestampProcessor.TypeName => new TimestampProcessor
            {
                Field = dto.Field ?? "",
                Formats = [.. (dto.Formats ?? ["iso8601"]).Select(f => f ?? "")],
                TimeZone = Blank(dto.TimeZone),
            },
            LevelProcessor.TypeName => new LevelProcessor
            {
                Field = dto.Field ?? PipelineFields.Level,
                Mapping = (dto.Mapping ?? new Dictionary<string, string?>()).ToDictionary(m => m.Key, m => m.Value ?? "", StringComparer.Ordinal),
            },
            GeoIpProcessor.TypeName => new GeoIpProcessor { Field = dto.Field ?? "", Target = Blank(dto.Target) },
            UserAgentProcessor.TypeName => new UserAgentProcessor { Field = dto.Field ?? "", Target = Blank(dto.Target) },
            LookupProcessor.TypeName => new LookupProcessor
            {
                Field = dto.Field ?? "",
                Table = dto.Table?.Trim() ?? "",
                KeyColumn = dto.KeyColumn?.Trim() ?? "",
                Columns = [.. (dto.Columns ?? []).Select(c => c ?? "")],
                Prefix = dto.Prefix ?? "",
                IgnoreCase = dto.IgnoreCase ?? false,
            },
            _ => null,
        };
        return processor is null ? null : processor with { Condition = Blank(dto.Condition), IgnoreFailure = dto.IgnoreFailure ?? false };

        static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    internal static IReadOnlyList<ProcessorDto> ToDto(IEnumerable<PipelineProcessor> processors) => [.. processors.Select(ToDto)];

    private static ProcessorDto ToDto(PipelineProcessor processor)
    {
        var dto = new ProcessorDto { Type = processor.Type, Condition = processor.Condition, IgnoreFailure = processor.IgnoreFailure };
        return processor switch
        {
            UnknownProcessor p => dto with { Raw = p.RawJson },
            ExtractProcessor p => dto with { Field = p.Field, Pattern = p.Pattern },
            SplitProcessor p => dto with { Field = p.Field, Delimiter = p.Delimiter, Columns = [.. p.Columns], Trim = p.Trim },
            JsonParseProcessor p => dto with { Field = p.Field, Target = p.Target },
            KeyValueProcessor p => dto with { Field = p.Field, PairSeparator = p.PairSeparator, ValueSeparator = p.ValueSeparator, Prefix = p.Prefix },
            RenameProcessor p => dto with { Field = p.Field, To = p.To },
            RemoveProcessor p => dto with { Fields = [.. p.Fields] },
            SetProcessor p => dto with { Field = p.Field, Value = p.Value, CopyFrom = p.CopyFrom },
            TimestampProcessor p => dto with { Field = p.Field, Formats = [.. p.Formats], TimeZone = p.TimeZone },
            LevelProcessor p => dto with { Field = p.Field, Mapping = p.Mapping.ToDictionary(m => m.Key, m => (string?)m.Value, StringComparer.Ordinal) },
            GeoIpProcessor p => dto with { Field = p.Field, Target = p.Target },
            UserAgentProcessor p => dto with { Field = p.Field, Target = p.Target },
            LookupProcessor p => dto with
            {
                Field = p.Field,
                Table = p.Table,
                KeyColumn = p.KeyColumn,
                Columns = [.. p.Columns],
                Prefix = p.Prefix,
                IgnoreCase = p.IgnoreCase,
            },
            _ => dto,
        };
    }

    // Types and counts only: patterns, values and conditions hold data that doesn't belong in the audit log.
    private static string Changes(IReadOnlyList<PipelineProcessor> before, IReadOnlyList<PipelineProcessor> after)
    {
        if (Pipeline.SameAs(before, after))
        {
            return "No change";
        }

        var types = after.Count == 0 ? "" : $" ({string.Join(", ", after.Select(p => p.Type))})";
        return $"{Count(after.Count)}{types}; was {Count(before.Count)}";

        static string Count(int n) => n == 1 ? "1 processor" : $"{n} processors";
    }

    /// <summary>
    /// One processor: <c>type</c> picks which of the other settings apply (see the docs); unused ones are left out of
    /// responses and ignored in requests. A stored processor this server can't read (<see cref="UnknownProcessor"/>) comes
    /// with <c>raw</c>, the processor as stored (its JSON text, as a string, so it goes back exactly as it was); sent back
    /// unchanged with <c>raw</c>, it is kept.
    /// </summary>
    public sealed record ProcessorDto
    {
        public string? Type { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Raw { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Condition { get; init; }

        public bool? IgnoreFailure { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Field { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Pattern { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Delimiter { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string?>? Columns { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Trim { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Target { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PairSeparator { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ValueSeparator { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Prefix { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? To { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string?>? Fields { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Value { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CopyFrom { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string?>? Formats { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TimeZone { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, string?>? Mapping { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Table { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? KeyColumn { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? IgnoreCase { get; init; }
    }

    public sealed record PipelineRequest(IReadOnlyList<ProcessorDto?>? Processors);

    /// <param name="Warnings">
    /// After a save: what saved but may not do what was meant (a processor kept unread, a value moved out of redaction's
    /// reach), keyed like validation errors (<c>processors[i].setting</c>). Left out of <c>GET</c>.
    /// </param>
    public sealed record PipelineDto(
        IReadOnlyList<ProcessorDto> Processors,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string[]>? Warnings = null);

    /// <param name="Scope"><c>global</c> (default): the processors run alone; <c>key</c>: after the saved global pipeline.</param>
    /// <param name="KeyId">With scope <c>key</c>: the key whose redaction rules <see cref="PipelineTestResult.Warnings"/> check (the default rules when left out).</param>
    public sealed record PipelineTestRequest(IReadOnlyList<ProcessorDto?>? Processors, JsonElement? Event, string? Line, string? Scope, int? KeyId = null);

    /// <param name="Warnings">As a save would return them (<see cref="PipelineDto.Warnings"/>).</param>
    public sealed record PipelineTestResult(LogEvent Input, LogEvent Output, IReadOnlyList<StepDto> Steps, IReadOnlyDictionary<string, string[]> Warnings);

    /// <param name="Outcome"><c>skipped</c> (condition didn't match), <c>nothing</c> (its field is missing), <c>applied</c> or <c>failed</c>.</param>
    public sealed record StepDto(string Pipeline, int Index, string Type, string Outcome, string? Error, IReadOnlyList<ChangeDto> Changes);

    /// <param name="Before">Null when the field was missing.</param>
    /// <param name="After">Null when the field is now missing.</param>
    public sealed record ChangeDto(string Field, JsonElement? Before, JsonElement? After);

    public sealed record NamedPatternDto(string Name, string Pattern, string Type, string Description);
}
