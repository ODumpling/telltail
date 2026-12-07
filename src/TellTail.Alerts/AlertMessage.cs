using System.Globalization;
using System.Text.Json;
using TellTail.Data.Alerts;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// What every channel says about a notification, already formatted: each notifier lays these out its own way.
/// </summary>
/// <param name="Status"><c>Firing</c>, <c>Still firing</c>, <c>Resolved</c> or <c>Test</c>.</param>
/// <param name="Title">The rule's title; for a group, with the group: <c>Errors — @Service = checkout</c>.</param>
/// <param name="Summary">One line: <c>[FIRING] Errors: count(*) = 4 (count(*) &gt; 3 in 1m)</c>.</param>
/// <param name="Value">The value as text (<c>no value</c> if none); null for a test.</param>
/// <param name="Link">
/// The Events page filtered by the rule's query (and group) and signals over its window (a metric rule: the metrics explorer
/// with its query, narrowed to the group); null without <c>Alerts:PublicUrl</c>.
/// </param>
/// <param name="Signals">
/// The signals narrowing the query, in words (<c>Errors · Service: api or web</c>, see <see cref="SignalFilter.Describe"/>);
/// null if none.
/// </param>
/// <param name="Group">The group of a grouped rule, in words (<c>@Service = checkout</c>); null for an ungrouped rule.</param>
/// <param name="Expected">
/// An anomaly rule: the value its baseline expected (<c>120</c>); null for a threshold rule, a test, or a series still learning.
/// </param>
/// <param name="Band">An anomaly rule: the usual range around <paramref name="Expected"/> (<c>95 to 145</c>); null with it.</param>
/// <param name="ErrorGroups">
/// An error-group rule's firing: the groups found, each with its page (null without <c>Alerts:PublicUrl</c>); null otherwise.
/// </param>
public sealed record AlertMessage(
    AlertNotification Notification,
    string Title,
    string Status,
    string Summary,
    string ValueName,
    string? Value,
    string Condition,
    string Window,
    string At,
    string? FiringSince,
    string Query,
    string? Link,
    string? Signals = null,
    string? Group = null,
    string? Expected = null,
    string? Band = null,
    IReadOnlyList<AlertMessageErrorGroup>? ErrorGroups = null)
{
    public AlertNotificationKind Kind => Notification.Kind;

    /// <summary>What <see cref="Link"/> opens, as a button or link says it: <c>Open events</c>, or <c>Open errors</c> for an error-group rule.</summary>
    public string LinkLabel => Notification.Rule.Kind == AlertRuleKind.ErrorGroups ? "Open errors" : "Open events";

    /// <summary>
    /// How many error groups an error-group rule found: more than <see cref="ErrorGroups"/> lists when past
    /// <see cref="ErrorGroupAlerts.MaxListed"/>.
    /// </summary>
    public long ErrorGroupsFound => Notification.Value is { } found ? (long)found : ErrorGroups?.Count ?? 0;

    public static AlertMessage From(AlertNotification n, string? publicUrl)
    {
        var rule = n.Rule;
        if (rule.Kind == AlertRuleKind.ErrorGroups)
        {
            return ErrorGroupsMessage(n, publicUrl);
        }

        var title = n.Group is { } group ? $"{rule.Title} — {group.Name}" : rule.Title;
        var valueName = ValueNameOf(rule.Query, n.Computed);
        var condition = AlertCondition.Describe(rule, valueName);
        var value = n.Kind == AlertNotificationKind.Test ? null : n.Value?.ToString(CultureInfo.InvariantCulture) ?? "no value";
        var band = n.Kind == AlertNotificationKind.Test ? null : n.Band;
        var expected = band is null ? null : AlertCondition.Number(band.Expected);
        var measured = expected is null ? $"{valueName} = {value} ({condition})" : $"{valueName} = {value}, expected {expected} ({condition})";
        var (status, summary) = n.Kind switch
        {
            AlertNotificationKind.Firing => (n.Reminder ? "Still firing" : "Firing",
                $"[FIRING] {title}: {measured}{(n.Reminder ? ", still firing" : "")}"),
            AlertNotificationKind.Resolved => ("Resolved", $"[RESOLVED] {title}: {measured}"),
            _ => ("Test", $"[TEST] {rule.Title}: test notification from TellTail"),
        };
        return new AlertMessage(
            n, title, status, summary, valueName, value, condition, AlertDuration.Format(rule.Window), Time(n.At),
            n.FiringSince is { } since ? Time(since) : null, rule.Query,
            AlertQuery.IsMetric(rule.Query)
                ? MetricsLink(publicUrl, rule.Query, n.At - rule.Window, n.At, n.Group)
                : EventsLink(publicUrl, rule.Query, n.At - rule.Window, n.At, [.. rule.Signals.Select(s => s.Id)], n.Group, n.Computed),
            SignalFilter.Describe(rule.Signals),
            n.Group?.Name,
            expected,
            band is null ? null : $"{AlertCondition.Number(band.Lower)} to {AlertCondition.Number(band.Upper)}");
    }

    /// <summary>
    /// An error-group rule's message: the value is how many groups were found, the condition says which (with the rule's
    /// service and environment), the summary names the first few, and the link opens the one group's page, or the Errors
    /// page (of the rule's service) for more.
    /// </summary>
    private static AlertMessage ErrorGroupsMessage(AlertNotification n, string? publicUrl)
    {
        var rule = n.Rule;
        var condition = ErrorGroupAlerts.Describe(rule);
        var groups = n.ErrorGroups ?? [];
        var count = n.Value is { } v ? (long)v : groups.Count;
        var value = n.Kind == AlertNotificationKind.Test ? null : count.ToString(CultureInfo.InvariantCulture);
        var named = string.Join("; ", groups.Take(3).Select(g => g.Title)) + (count > 3 ? "; …" : "");
        var (status, summary) = n.Kind switch
        {
            AlertNotificationKind.Firing => ("Firing", $"[FIRING] {rule.Title}: {count} {condition}{(groups.Count > 0 ? ": " + named : "")}"),
            AlertNotificationKind.Resolved => ("Resolved", $"[RESOLVED] {rule.Title}"),
            _ => ("Test", $"[TEST] {rule.Title}: test notification from TellTail"),
        };
        var root = Root(publicUrl);
        var listed = groups.Select(g => new AlertMessageErrorGroup(
            g.Fingerprint, g.Title, g.Regressed ? "regressed" : "new", root is null ? null : $"{root}/errors/{g.Fingerprint}")).ToList();
        var link = root is null ? null
            : listed is [{ Link: { } one }] && count == 1 ? one
            : $"{root}/errors" + (rule.ErrorGroupService is { } service ? $"?service={Uri.EscapeDataString(service)}" : "");
        return new AlertMessage(
            n, rule.Title, status, summary, "error groups", value, condition, AlertDuration.Format(rule.Interval), Time(n.At),
            n.FiringSince is { } since && n.Kind != AlertNotificationKind.Test ? Time(since) : null, "", link, ErrorGroups: listed);
    }

    // The public URL's root (no final `/`), if it is an absolute http(s) URL.
    private static string? Root(string? publicUrl) =>
        !string.IsNullOrWhiteSpace(publicUrl) && Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var root)
            && (root.Scheme == Uri.UriSchemeHttp || root.Scheme == Uri.UriSchemeHttps)
            ? root.GetLeftPart(UriPartial.Path).TrimEnd('/')
            : null;

    /// <summary><c>2026-12-03 12:00:00 UTC</c>.</summary>
    public static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>
    /// <c>{publicUrl}/events?filter=…&amp;signals=…&amp;from=…&amp;to=…</c>: the events the rule counts (a
    /// <c>select</c>'s <c>where</c>, else the filter itself, narrowed by <paramref name="signalIds"/>), and for a
    /// <paramref name="group"/> its key values (those that are text, numbers, booleans or missing, and not shortened).
    /// Null if <paramref name="publicUrl"/> isn't an absolute http(s) URL. <paramref name="computed"/>: the computed fields
    /// the query may use (none if null).
    /// </summary>
    public static string? EventsLink(
        string? publicUrl, string query, DateTimeOffset from, DateTimeOffset to, IReadOnlyCollection<int>? signalIds = null, AlertGroupKey? group = null,
        ComputedFields? computed = null)
    {
        if (string.IsNullOrWhiteSpace(publicUrl) || !Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var root)
            || (root.Scheme != Uri.UriSchemeHttp && root.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var filter = Filter(query, computed);
        if (group is not null && GroupFilter(group, computed, TqlTarget.Events) is { } narrowed)
        {
            var combined = filter is { Length: > 0 } ? $"({filter}) and {narrowed}" : narrowed;
            filter = Parses(combined, computed) ? combined : filter;
        }

        var signals = signalIds is { Count: > 0 }
            ? $"signals={string.Join(',', signalIds.Distinct().Order())}&"
            : "";
        var search = (filter is { Length: > 0 } ? $"filter={Uri.EscapeDataString(filter)}&" : "")
            + signals + $"from={Instant(from)}&to={Instant(to)}";
        return $"{root.GetLeftPart(UriPartial.Path).TrimEnd('/')}/events?{search}";
    }

    /// <summary>
    /// <c>{publicUrl}/metrics?query=…&amp;from=…&amp;to=…</c>: a metric rule's query in the metrics explorer, for a
    /// <paramref name="group"/> narrowed to its key values like <see cref="EventsLink"/>. Null if <paramref name="publicUrl"/>
    /// isn't an absolute http(s) URL or the query is invalid.
    /// </summary>
    public static string? MetricsLink(string? publicUrl, string query, DateTimeOffset from, DateTimeOffset to, AlertGroupKey? group = null)
    {
        if (string.IsNullOrWhiteSpace(publicUrl) || !Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var root)
            || (root.Scheme != Uri.UriSchemeHttp && root.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        MetricQuery parsed;
        try
        {
            parsed = AlertQuery.ParseMetric(query);
        }
        catch (TqlException)
        {
            return null;
        }

        var where = parsed.Where is { } w ? query.Substring(w.Span.Start, w.Span.Length) : null;
        if (group is not null && GroupFilter(group, null, TqlTarget.Metrics) is { } narrowed)
        {
            where = where is { Length: > 0 } ? $"({where}) and {narrowed}" : narrowed;
        }

        var text = $"metric {parsed.AggregateName}" + (where is null ? "" : $" where {where}")
            + (parsed.GroupBy.Count == 0 ? "" : " group by " + string.Join(", ", parsed.GroupBy));
        var link = ParsesAsMetric(text) ? text : query.Trim();
        return $"{root.GetLeftPart(UriPartial.Path).TrimEnd('/')}/metrics?query={Uri.EscapeDataString(link)}&from={Instant(from)}&to={Instant(to)}";

        static bool ParsesAsMetric(string text)
        {
            try
            {
                TqlParser.ParseMetric(text);
                return true;
            }
            catch (TqlException)
            {
                return false;
            }
        }
    }

    private static string Instant(DateTimeOffset at) =>
        Uri.EscapeDataString(at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

    private static string? Filter(string query, ComputedFields? computed)
    {
        if (!TqlParser.IsAggregate(query))
        {
            return query.Trim();
        }

        try
        {
            return AlertQuery.Parse(query, computed).Where is { } where ? query.Substring(where.Span.Start, where.Span.Length) : null;
        }
        catch (TqlException)
        {
            return null;
        }
    }

    /// <summary><c>@Service = 'checkout' and Status = 500</c> for a group's key values; null if none can be written.</summary>
    private static string? GroupFilter(AlertGroupKey group, ComputedFields? computed, TqlTarget target)
    {
        try
        {
            using var values = JsonDocument.Parse(group.Values);
            var parts = new List<string>();
            foreach (var key in values.RootElement.EnumerateObject())
            {
                // A shortened value would match nothing (or the wrong events): its key is left out.
                var literal = group.IsShortened(key.Name) ? null : key.Value.ValueKind switch
                {
                    JsonValueKind.String => new StringLiteral(key.Value.GetString()!, default).ToString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => key.Value.GetRawText(),
                    JsonValueKind.Null => "null",
                    _ => null,
                };

                // Each condition on its own, so one that doesn't parse (a type the property can't compare with) only
                // leaves its key out.
                if (literal is not null && $"{key.Name} = {literal}" is var part && Parses(part, computed, target))
                {
                    parts.Add(part);
                }
            }

            return parts.Count == 0 ? null : string.Join(" and ", parts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Parses(string filter, ComputedFields? computed, TqlTarget target = TqlTarget.Events)
    {
        try
        {
            TqlParser.Parse(filter, target, target == TqlTarget.Events ? computed ?? ComputedFields.Empty : ComputedFields.Empty);
            return true;
        }
        catch (TqlException)
        {
            return false;
        }
    }

    private static string ValueNameOf(string query, ComputedFields? computed)
    {
        try
        {
            return AlertQuery.IsMetric(query) ? AlertQuery.ParseMetric(query).AggregateName : AlertQuery.Parse(query, computed).Aggregates[0].ToString();
        }
        catch (TqlException)
        {
            return "value";
        }
    }
}

/// <summary>One group an error-group rule's notification lists.</summary>
/// <param name="Status"><c>new</c> or <c>regressed</c>.</param>
/// <param name="Link">The group's page; null without <c>Alerts:PublicUrl</c>.</param>
public sealed record AlertMessageErrorGroup(string Fingerprint, string Title, string Status, string? Link);
