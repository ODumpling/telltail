using Microsoft.EntityFrameworkCore;
using TellTail.Alerts.Webhooks;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>A rule as submitted for create or update; every field is required except the webhook and muted.</summary>
public sealed record AlertRuleInput(
    string? Title,
    string? Query,
    string? Operator,
    double? Threshold,
    string? Window,
    string? Interval,
    string? SuppressFor,
    bool? Muted,
    string? WebhookUrl,
    string? WebhookSecret);

/// <summary>Field errors for an <see cref="AlertRuleInput"/>; <c>QuerySpan</c> locates a query error.</summary>
public sealed record AlertRuleErrors(IReadOnlyDictionary<string, string[]> Errors, TextSpan? QuerySpan);

/// <summary>Validates, stores and lists alert rules and their history.</summary>
public sealed class AlertRuleService(MetadataDbContext db, WebhookNotifier webhook, TimeProvider time)
{
    public static readonly TimeSpan MinWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(1);
    public static readonly TimeSpan MaxSuppress = TimeSpan.FromDays(30);

    public async Task<IReadOnlyList<AlertRule>> ListAsync(CancellationToken cancellationToken = default) =>
        await db.AlertRules.AsNoTracking().OrderBy(r => r.Title).ThenBy(r => r.Id).ToListAsync(cancellationToken);

    public Task<AlertRule?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.AlertRules.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <summary>Newest first.</summary>
    public async Task<IReadOnlyList<AlertHistoryEntry>> HistoryAsync(int id, int limit, CancellationToken cancellationToken = default) =>
        await db.AlertHistory.AsNoTracking().Where(h => h.RuleId == id).OrderByDescending(h => h.Id)
            .Take(Math.Clamp(limit, 1, AlertRunner.MaxHistory)).ToListAsync(cancellationToken);

    /// <summary>The new rule, or why the input is invalid.</summary>
    public async Task<(AlertRule? Rule, AlertRuleErrors? Errors)> CreateAsync(AlertRuleInput input, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var rule = new AlertRule { Title = "", Query = "", CreatedAt = now };
        if (Apply(input, rule) is { } errors)
        {
            return (null, errors);
        }

        rule.UpdatedAt = now;
        db.AlertRules.Add(rule);
        await db.SaveChangesAsync(cancellationToken);
        return (rule, null);
    }

    /// <summary>
    /// Replaces the rule's settings (its state is kept; it is evaluated again on the next scheduler pass).
    /// (null, null) if it doesn't exist.
    /// </summary>
    public async Task<(AlertRule? Rule, AlertRuleErrors? Errors)> UpdateAsync(int id, AlertRuleInput input, CancellationToken cancellationToken = default)
    {
        var rule = await db.AlertRules.FindAsync([id], cancellationToken);
        if (rule is null)
        {
            return (null, null);
        }

        var previousUrl = rule.WebhookUrl;
        if (Apply(input, rule) is { } errors)
        {
            return (null, errors);
        }

        if (rule.WebhookUrl != previousUrl)
        {
            // A new receiver hasn't seen this firing: notify it afresh (and don't send it a resolve it can't match).
            rule.FiringNotified = false;
            rule.LastNotifiedAt = null;
            rule.NotificationError = null;
        }

        rule.UpdatedAt = time.GetUtcNow();
        rule.LastEvaluatedAt = null;
        await db.SaveChangesAsync(cancellationToken);
        return (rule, null);
    }

    /// <summary>Mutes or unmutes; null if the rule doesn't exist.</summary>
    public async Task<AlertRule?> SetMutedAsync(int id, bool muted, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var updated = await db.AlertRules.Where(r => r.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Muted, muted).SetProperty(r => r.UpdatedAt, now), cancellationToken);
        return updated == 0 ? null : await GetAsync(id, cancellationToken);
    }

    /// <summary>Deletes the rule and its history; false if it doesn't exist.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        await db.AlertRules.Where(r => r.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>Copies valid input onto <paramref name="rule"/>; returns the errors instead if any field is invalid.</summary>
    private AlertRuleErrors? Apply(AlertRuleInput input, AlertRule rule)
    {
        var errors = new Dictionary<string, string[]>();
        TextSpan? querySpan = null;

        var title = input.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > AlertRule.MaxTitleLength || title.Contains('\0'))
        {
            errors["title"] = [$"Enter a title of 1–{AlertRule.MaxTitleLength} characters."];
        }

        var query = input.Query?.Trim() ?? "";
        try
        {
            AlertQuery.Parse(query);
        }
        catch (TqlException ex)
        {
            errors["query"] = [ex.Message];
            querySpan = ex.Span;
        }

        var op = AlertCondition.Parse(input.Operator);
        if (op is null)
        {
            errors["operator"] = ["Choose >, >=, < or <=."];
        }

        if (input.Threshold is not { } threshold || !double.IsFinite(threshold))
        {
            errors["threshold"] = ["Enter a number."];
        }

        var window = Duration(input.Window, "window", MinWindow, MaxWindow, errors);
        var interval = Duration(input.Interval, "interval", MinInterval, MaxInterval, errors);
        var suppress = Duration(input.SuppressFor, "suppressFor", TimeSpan.Zero, MaxSuppress, errors);

        var url = string.IsNullOrWhiteSpace(input.WebhookUrl) ? null : input.WebhookUrl.Trim();
        if (url is not null && webhook.Validate(url) is { } urlError)
        {
            errors["webhookUrl"] = [urlError];
        }

        var secret = string.IsNullOrEmpty(input.WebhookSecret) ? null : input.WebhookSecret;
        if (secret is { Length: > AlertRule.MaxSecretLength } || secret?.Contains('\0') == true)
        {
            errors["webhookSecret"] = [$"Use at most {AlertRule.MaxSecretLength} characters."];
        }

        if (errors.Count > 0)
        {
            return new AlertRuleErrors(errors, querySpan);
        }

        rule.Title = title;
        rule.Query = query;
        rule.Operator = op!.Value;
        rule.Threshold = input.Threshold!.Value;
        rule.Window = window;
        rule.Interval = interval;
        rule.SuppressFor = suppress;
        rule.Muted = input.Muted ?? false;
        rule.WebhookUrl = url;
        rule.WebhookSecret = secret;
        return null;
    }

    private static TimeSpan Duration(string? text, string field, TimeSpan min, TimeSpan max, Dictionary<string, string[]> errors)
    {
        if (AlertDuration.TryParse(text, out var duration) && duration >= min && duration <= max)
        {
            return duration;
        }

        errors[field] = [$"Enter a duration from {AlertDuration.Format(min)} to {AlertDuration.Format(max)}, such as 30s, 5m, 1h or 1d."];
        return default;
    }
}
