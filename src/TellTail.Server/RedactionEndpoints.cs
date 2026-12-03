using System.Globalization;
using TellTail.Core.Redaction;
using TellTail.Data.Audit;
using TellTail.Data.Redaction;
using TellTail.Ingest.Redaction;

namespace TellTail.Server;

/// <summary>
/// Ingest redaction rules (Admins): the default rules at <c>/api/redaction</c> (get, replace) and one API key's own rules at
/// <c>PUT /api/apikeys/{id}/redaction</c> (returned with the key by <c>GET /api/apikeys</c>).
/// </summary>
public static class RedactionEndpoints
{
    private static readonly AuditTarget RedactionTarget = new(AuditTargets.Settings, "redaction", "Redaction");

    public static RouteGroupBuilder MapRedactionEndpoints(this RouteGroupBuilder api)
    {
        var redaction = api.MapGroup("/redaction").RequireAuthorization(UserAuthentication.AdminPolicy);
        redaction.MapGet("", Get).WithName("GetRedaction");
        redaction.MapPut("", Save).WithName("SaveRedaction");
        api.MapPut("/apikeys/{id:int}/redaction", SaveKeyRules).WithName("SaveApiKeyRedaction").RequireAuthorization(UserAuthentication.AdminPolicy);
        return api;
    }

    private static async Task<IResult> Get(RedactionSettingsService settings, CancellationToken cancellationToken) =>
        TypedResults.Ok(new RedactionDto(ToDto(await settings.GetDefaultsAsync(cancellationToken)), ToDto(RedactionRule.Defaults)));

    private static async Task<IResult> Save(
        RedactionRequest request, RedactionSettingsService settings, IngestRedaction redaction, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Parse(request.Rules, allowKeep: false, out var rules) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var before = await settings.SaveDefaultsAsync(rules, cancellationToken);
        redaction.Invalidate();
        await audit.RecordAsync(AuditActions.RedactionUpdate, RedactionTarget, Changes(before, rules), cancellationToken: cancellationToken);
        return TypedResults.Ok(new RedactionDto(ToDto(rules), ToDto(RedactionRule.Defaults)));
    }

    private static async Task<IResult> SaveKeyRules(
        int id, RedactionRequest request, RedactionSettingsService settings, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Parse(request.Rules, allowKeep: true, out var rules) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (await settings.SaveKeyRulesAsync(id, rules, cancellationToken) is not var (key, before))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            AuditActions.ApiKeyRedactionUpdate,
            new AuditTarget(AuditTargets.ApiKey, key.Id.ToString(CultureInfo.InvariantCulture), key.Title),
            Changes(before, rules),
            cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(rules));
    }

    /// <summary>Validates the rules; returns the field errors (keyed <c>rules</c> or <c>rules[i]</c>), or null.</summary>
    private static Dictionary<string, string[]>? Parse(IReadOnlyList<RuleDto?>? input, bool allowKeep, out List<RedactionRule> rules)
    {
        rules = [];
        var errors = new Dictionary<string, string[]>();
        if (input is null || input.Count > RedactionRule.MaxRules)
        {
            errors["rules"] = [$"Send a list of at most {RedactionRule.MaxRules} rules."];
            return errors;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < input.Count; i++)
        {
            var pattern = input[i]?.Pattern?.Trim() ?? "";
            RedactionAction? action = input[i]?.Action?.ToLowerInvariant() switch
            {
                "mask" => RedactionAction.Mask,
                "drop" => RedactionAction.Drop,
                "keep" when allowKeep => RedactionAction.Keep,
                _ => null,
            };
            if (pattern.Length == 0 || pattern.Length > RedactionRule.MaxPatternLength || pattern.Any(char.IsControl))
            {
                errors[$"rules[{i}]"] = [$"A property name or glob of 1–{RedactionRule.MaxPatternLength} characters is required."];
            }
            else if (action is null)
            {
                errors[$"rules[{i}]"] = [allowKeep ? "Action must be mask, drop or keep." : "Action must be mask or drop."];
            }
            else if (!seen.Add(pattern))
            {
                errors[$"rules[{i}]"] = [$"'{pattern}' is already in the list."];
            }
            else
            {
                rules.Add(new RedactionRule(pattern, action.Value));
            }
        }

        if (errors.Count == 0)
        {
            try
            {
                _ = new RedactionRuleSet(rules);
            }
            catch (NotSupportedException)
            {
                errors["rules"] = ["These rules are too complex to match quickly; use fewer or simpler patterns."];
            }
        }

        return errors.Count > 0 ? errors : null;
    }

    // Patterns are names, not values, so they are safe to record.
    private static string Changes(IReadOnlyList<RedactionRule> before, IReadOnlyList<RedactionRule> after)
    {
        var old = before.ToDictionary(r => r.Pattern, r => r.Action, StringComparer.OrdinalIgnoreCase);
        var added = after.Where(r => !old.ContainsKey(r.Pattern)).Select(Describe).ToList();
        var changed = after.Where(r => old.TryGetValue(r.Pattern, out var action) && action != r.Action).Select(Describe).ToList();
        var removed = before.Where(r => !after.Any(a => a.Pattern.Equals(r.Pattern, StringComparison.OrdinalIgnoreCase))).Select(r => r.Pattern).ToList();
        var parts = new List<string>();
        if (added.Count > 0)
        {
            parts.Add($"Added: {string.Join(", ", added)}");
        }

        if (changed.Count > 0)
        {
            parts.Add($"Changed: {string.Join(", ", changed)}");
        }

        if (removed.Count > 0)
        {
            parts.Add($"Removed: {string.Join(", ", removed)}");
        }

        return parts.Count == 0 ? "No change" : string.Join("; ", parts);

        static string Describe(RedactionRule rule) => $"{rule.Pattern} ({ActionName(rule.Action)})";
    }

    private static string ActionName(RedactionAction action) => action.ToString().ToLowerInvariant();

    internal static IReadOnlyList<RuleDto> ToDto(IEnumerable<RedactionRule> rules) =>
        [.. rules.Select(r => new RuleDto(r.Pattern, ActionName(r.Action)))];

    /// <param name="Action"><c>mask</c>, <c>drop</c> or (API key rules only) <c>keep</c>.</param>
    public sealed record RuleDto(string? Pattern, string? Action);

    public sealed record RedactionRequest(IReadOnlyList<RuleDto?>? Rules);

    /// <param name="Defaults">The built-in default rules, to restore them.</param>
    public sealed record RedactionDto(IReadOnlyList<RuleDto> Rules, IReadOnlyList<RuleDto> Defaults);
}
