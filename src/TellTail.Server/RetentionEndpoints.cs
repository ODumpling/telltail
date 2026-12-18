using Microsoft.AspNetCore.Mvc;
using TellTail.Data.Audit;
using TellTail.Data.Retention;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Default retention policy (signals and the audit log): <c>/api/retention</c> (get, save) and <c>/api/retention/run</c> (apply now).
/// Admins only (a setting).
/// </summary>
public static class RetentionEndpoints
{
    private static readonly AuditTarget RetentionTarget = new(AuditTargets.Settings, "retention", "Retention");

    public static RouteGroupBuilder MapRetentionEndpoints(this RouteGroupBuilder api)
    {
        var retention = api.MapGroup("/retention").RequireAuthorization(UserAuthentication.AdminPolicy);
        retention.MapGet("", Get).WithName("GetRetention");
        retention.MapPut("", Save).WithName("SaveRetention");
        retention.MapPost("/run", Run).WithName("RunRetention");
        return api;
    }

    private static async Task<IResult> Get(
        RetentionSettingsService settings, RetentionRunner runner, [FromServices] DuckDbEventStore? embedded, CancellationToken cancellationToken) =>
        TypedResults.Ok(ToDto(await settings.GetAsync(cancellationToken), runner.LastRun, embedded is not null));

    private static async Task<IResult> Save(
        RetentionRequest request, RetentionSettingsService settings, RetentionRunner runner, IAuditLog audit, TimeProvider time,
        [FromServices] DuckDbEventStore? embedded, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        Validate(request.EventsDays, "eventsDays", errors);
        Validate(request.SpansDays, "spansDays", errors);
        Validate(request.MetricsDays, "metricsDays", errors);
        Validate(request.ProfilesDays, "profilesDays", errors);
        Validate(request.AuditDays, "auditDays", errors);
        ValidateRules(request.EventRules, embedded is not null, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var rules = request.EventRules?.Select(r => new EventRetentionRule(r.Filter.Trim(), r.Days)).ToList();
        var before = await settings.GetAsync(cancellationToken);
        var saved = await settings.SaveAsync(
            request.EventsDays, request.SpansDays, request.MetricsDays, request.AuditDays, rules, request.ProfilesDays, cancellationToken, before, time.GetUtcNow());
        var changes = Changes(
            ("Events", before.EventsDays, saved.EventsDays), ("Spans", before.SpansDays, saved.SpansDays),
            ("Metrics", before.MetricsDays, saved.MetricsDays), ("Profiles", before.ProfilesDays, saved.ProfilesDays), ("Audit log", before.AuditDays, saved.AuditDays));
        if (!before.EventRules.SequenceEqual(saved.EventRules))
        {
            var ruleChange = $"Event rules: {Rules(before.EventRules)} → {Rules(saved.EventRules)}";
            changes = changes == "No change" ? ruleChange : $"{changes}; {ruleChange}";
        }

        await audit.RecordAsync(AuditActions.RetentionUpdate, RetentionTarget, changes, cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(saved, runner.LastRun, embedded is not null));
    }

    private static async Task<IResult> Run(RetentionRunner runner, IAuditLog audit, CancellationToken cancellationToken)
    {
        var run = await runner.RunAsync(cancellationToken);
        await audit.RecordAsync(
            AuditActions.RetentionRun,
            RetentionTarget,
            run.Error is not null ? "The run failed; see the server log."
                : run.Paused && (run.SegmentsDeleted > 0 || run.SegmentsRewritten > 0)
                    ? $"Stopped part-way (a ClickHouse migration paused retention): deleted {run.SegmentsDeleted} segments, rewrote {run.SegmentsRewritten}, deleted {run.AuditEntriesDeleted} audit entries"
                : run.Paused ? $"Skipped: a ClickHouse cutover was running; deleted {run.AuditEntriesDeleted} audit entries"
                : $"Deleted {run.SegmentsDeleted} segments, rewrote {run.SegmentsRewritten}, deleted {run.AuditEntriesDeleted} audit entries",
            run.Error is null ? AuditOutcome.Success : AuditOutcome.Failure,
            cancellationToken: cancellationToken);
        return TypedResults.Ok(run);
    }

    private static string Changes(params (string Name, int? Before, int? After)[] limits)
    {
        var changed = limits.Where(l => l.Before != l.After).Select(l => $"{l.Name}: {Days(l.Before)} → {Days(l.After)}").ToList();
        return changed.Count == 0 ? "No change" : string.Join("; ", changed);

        static string Days(int? days) => days is { } d ? $"{d} days" : "forever";
    }

    private static string Rules(List<EventRetentionRule> rules) =>
        rules.Count == 0 ? "none" : string.Join(", ", rules.Select(r => $"{r.Filter} ({r.Days} days)"));

    /// <summary>Each rule: a TQL filter (not an aggregate) and 1 to <see cref="RetentionSettings.MaxDays"/> days. Embedded storage only.</summary>
    private static void ValidateRules(IReadOnlyList<EventRuleDto>? rules, bool supported, Dictionary<string, string[]> errors)
    {
        if (rules is null)
        {
            return;
        }

        if (rules.Count > 0 && !supported)
        {
            errors["eventRules"] = ["Per-filter rules need embedded storage; on ClickHouse only the events limit applies."];
            return;
        }

        if (rules.Count > EventRetentionRule.MaxRules)
        {
            errors["eventRules"] = [$"Add at most {EventRetentionRule.MaxRules} rules."];
            return;
        }

        for (var i = 0; i < rules.Count; i++)
        {
            if (rules[i] is null)
            {
                errors[$"eventRules[{i}]"] = ["Enter a filter and a number of days."];
                continue;
            }

            var filter = rules[i].Filter?.Trim() ?? "";
            if (filter.Length == 0 || filter.Length > EventRetentionRule.MaxFilterLength)
            {
                errors[$"eventRules[{i}].filter"] = [$"Enter a filter of up to {EventRetentionRule.MaxFilterLength} characters."];
            }
            else
            {
                try
                {
                    TqlParser.Parse(filter);
                }
                catch (TqlException e)
                {
                    errors[$"eventRules[{i}].filter"] = [e.Message];
                }
            }

            if (rules[i].Days is < 1 or > RetentionSettings.MaxDays)
            {
                errors[$"eventRules[{i}].days"] = [$"Enter a number of days from 1 to {RetentionSettings.MaxDays}."];
            }
        }
    }

    private static void Validate(int? days, string field, Dictionary<string, string[]> errors)
    {
        if (days is < 1 or > RetentionSettings.MaxDays)
        {
            errors[field] = [$"Enter a number of days from 1 to {RetentionSettings.MaxDays}, or leave it empty to keep everything."];
        }
    }

    private static RetentionDto ToDto(RetentionSettings settings, RetentionRun? lastRun, bool rulesSupported) =>
        new(settings.EventsDays, settings.SpansDays, settings.AuditDays, lastRun)
        {
            MetricsDays = settings.MetricsDays,
            ProfilesDays = settings.ProfilesDays,
            EventRules = [.. settings.EventRules.Select(r => new EventRuleDto(r.Filter, r.Days))],
            EventRulesSupported = rulesSupported,
        };

    /// <summary>
    /// Days to keep each signal and the audit log; <c>null</c> (or omitted) keeps it forever. <paramref name="EventRules"/>
    /// replace the saved ones (first match wins); omitted keeps them.
    /// </summary>
    public sealed record RetentionRequest(
        int? EventsDays, int? SpansDays, int? AuditDays, IReadOnlyList<EventRuleDto>? EventRules = null, int? MetricsDays = null, int? ProfilesDays = null);

    /// <summary>Events matching <paramref name="Filter"/> (TQL) are kept <paramref name="Days"/> days.</summary>
    public sealed record EventRuleDto(string Filter, int Days);

    /// <param name="EventRulesSupported"><c>false</c> on ClickHouse, where only the per-signal limits apply.</param>
    public sealed record RetentionDto(int? EventsDays, int? SpansDays, int? AuditDays, RetentionRun? LastRun)
    {
        public int? MetricsDays { get; init; }

        public int? ProfilesDays { get; init; }

        public IReadOnlyList<EventRuleDto> EventRules { get; init; } = [];

        public bool EventRulesSupported { get; init; }
    }
}
