using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;
using TellTail.Data.Audit;
using TellTail.Data.Pipelines;
using TellTail.Ingest;
using TellTail.Ingest.Pipelines;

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

    private static readonly AuditTarget PipelineTarget = new(AuditTargets.Settings, "pipeline", "Parsing pipeline");

    private static readonly string[] Types =
    [
        ExtractProcessor.TypeName, SplitProcessor.TypeName, JsonParseProcessor.TypeName, KeyValueProcessor.TypeName, RenameProcessor.TypeName,
        RemoveProcessor.TypeName, SetProcessor.TypeName, TimestampProcessor.TypeName, LevelProcessor.TypeName,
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
        PipelineRequest request, PipelineService service, ParsingPipelines pipelines, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Parse(request.Processors, Pipeline.MaxGlobalProcessors, out var processors) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var before = await service.SaveGlobalAsync(processors, cancellationToken);
        pipelines.Invalidate();
        await audit.RecordAsync(AuditActions.PipelineUpdate, PipelineTarget, Changes(before, processors), cancellationToken: cancellationToken);
        return TypedResults.Ok(new PipelineDto(ToDto(processors)));
    }

    private static async Task<IResult> SaveKeyPipeline(
        int id, PipelineRequest request, PipelineService service, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Parse(request.Processors, Pipeline.MaxKeyProcessors, out var processors) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (await service.SaveKeyPipelineAsync(id, processors, cancellationToken) is not var (key, before))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            AuditActions.ApiKeyPipelineUpdate,
            new AuditTarget(AuditTargets.ApiKey, key.Id.ToString(CultureInfo.InvariantCulture), key.Title),
            Changes(before, processors),
            cancellationToken: cancellationToken);
        return TypedResults.Ok(new PipelineDto(ToDto(processors)));
    }

    private static IResult Patterns() =>
        TypedResults.Ok(NamedPatterns.All.Values.Select(p => new NamedPatternDto(p.Name, p.Expression, p.Number ? "number" : "string", p.Description)));

    /// <summary>
    /// Runs the request's processors (unsaved) on its <c>event</c> (a JSON object: CLEF when it has <c>@t</c>, else as
    /// JSON ingest takes it) or <c>line</c> (plain text, the message); with <c>scope: "key"</c> the saved global pipeline runs
    /// first, as for a key's events.
    /// </summary>
    private static async Task<IResult> Test(PipelineTestRequest request, ParsingPipelines pipelines, TimeProvider time, CancellationToken cancellationToken)
    {
        var asKey = request.Scope?.ToLowerInvariant() switch
        {
            null or "" or "global" => false,
            "key" => true,
            _ => (bool?)null,
        };
        var errors = Parse(request.Processors, asKey == true ? Pipeline.MaxKeyProcessors : Pipeline.MaxGlobalProcessors, out var processors)
            ?? new Dictionary<string, string[]>();
        if (asKey is null)
        {
            errors["scope"] = ["Scope must be global or key."];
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

        var (output, steps) = await pipelines.TestAsync(input, processors, asKey == true, cancellationToken);
        return TypedResults.Ok(new PipelineTestResult(
            input,
            output,
            [.. steps.Select(s => new StepDto(
                s.Pipeline, s.Index, s.Type, OutcomeName(s.Outcome), s.Error, [.. s.Changes.Select(c => new ChangeDto(c.Field, c.Before, c.After))]))]));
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
    /// </summary>
    private static Dictionary<string, string[]>? Parse(IReadOnlyList<ProcessorDto?>? input, int max, out List<PipelineProcessor> processors)
    {
        processors = [];
        var errors = new Dictionary<string, string[]>();
        if (input is null || input.Count > max)
        {
            errors["processors"] = [$"Send a list of at most {max} processors."];
            return errors;
        }

        for (var i = 0; i < input.Count; i++)
        {
            var key = $"processors[{i}]";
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
                processors.Add(processor);
            }
            catch (PipelineConfigException ex)
            {
                errors[$"{key}.{ex.Field}"] = [ex.Message];
            }
        }

        return errors.Count > 0 ? errors : null;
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
            ExtractProcessor p => dto with { Field = p.Field, Pattern = p.Pattern },
            SplitProcessor p => dto with { Field = p.Field, Delimiter = p.Delimiter, Columns = [.. p.Columns], Trim = p.Trim },
            JsonParseProcessor p => dto with { Field = p.Field, Target = p.Target },
            KeyValueProcessor p => dto with { Field = p.Field, PairSeparator = p.PairSeparator, ValueSeparator = p.ValueSeparator, Prefix = p.Prefix },
            RenameProcessor p => dto with { Field = p.Field, To = p.To },
            RemoveProcessor p => dto with { Fields = [.. p.Fields] },
            SetProcessor p => dto with { Field = p.Field, Value = p.Value, CopyFrom = p.CopyFrom },
            TimestampProcessor p => dto with { Field = p.Field, Formats = [.. p.Formats], TimeZone = p.TimeZone },
            LevelProcessor p => dto with { Field = p.Field, Mapping = p.Mapping.ToDictionary(m => m.Key, m => (string?)m.Value, StringComparer.Ordinal) },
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
    /// responses and ignored in requests.
    /// </summary>
    public sealed record ProcessorDto
    {
        public string? Type { get; init; }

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
    }

    public sealed record PipelineRequest(IReadOnlyList<ProcessorDto?>? Processors);

    public sealed record PipelineDto(IReadOnlyList<ProcessorDto> Processors);

    /// <param name="Scope"><c>global</c> (default): the processors run alone; <c>key</c>: after the saved global pipeline.</param>
    public sealed record PipelineTestRequest(IReadOnlyList<ProcessorDto?>? Processors, JsonElement? Event, string? Line, string? Scope);

    public sealed record PipelineTestResult(LogEvent Input, LogEvent Output, IReadOnlyList<StepDto> Steps);

    /// <param name="Outcome"><c>skipped</c> (condition didn't match), <c>nothing</c> (its field is missing), <c>applied</c> or <c>failed</c>.</param>
    public sealed record StepDto(string Pipeline, int Index, string Type, string Outcome, string? Error, IReadOnlyList<ChangeDto> Changes);

    /// <param name="Before">Null when the field was missing.</param>
    /// <param name="After">Null when the field is now missing.</param>
    public sealed record ChangeDto(string Field, JsonElement? Before, JsonElement? After);

    public sealed record NamedPatternDto(string Name, string Pattern, string Type, string Description);
}
