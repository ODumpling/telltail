using System.Globalization;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// What every channel says about a notification, already formatted: each notifier lays these out its own way.
/// </summary>
/// <param name="Status"><c>Firing</c>, <c>Still firing</c>, <c>Resolved</c> or <c>Test</c>.</param>
/// <param name="Summary">One line: <c>[FIRING] Errors: count(*) = 4 (count(*) &gt; 3 in 1m)</c>.</param>
/// <param name="Value">The value as text (<c>no value</c> if none); null for a test.</param>
/// <param name="Link">
/// The Events page filtered by the rule's query and signals over its window; null without <c>Alerts:PublicUrl</c>.
/// </param>
/// <param name="Signals">
/// The signals narrowing the query, in words (<c>Errors · Service: api or web</c>, see <see cref="SignalFilter.Describe"/>);
/// null if none.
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
    string? Signals = null)
{
    public AlertNotificationKind Kind => Notification.Kind;

    public static AlertMessage From(AlertNotification n, string? publicUrl)
    {
        var rule = n.Rule;
        var valueName = ValueNameOf(rule.Query);
        var condition = AlertCondition.Describe(rule, valueName);
        var value = n.Kind == AlertNotificationKind.Test ? null : n.Value?.ToString(CultureInfo.InvariantCulture) ?? "no value";
        var (status, summary) = n.Kind switch
        {
            AlertNotificationKind.Firing => (n.Reminder ? "Still firing" : "Firing",
                $"[FIRING] {rule.Title}: {valueName} = {value} ({condition}){(n.Reminder ? ", still firing" : "")}"),
            AlertNotificationKind.Resolved => ("Resolved", $"[RESOLVED] {rule.Title}: {valueName} = {value} ({condition})"),
            _ => ("Test", $"[TEST] {rule.Title}: test notification from TellTail"),
        };
        return new AlertMessage(
            n, rule.Title, status, summary, valueName, value, condition, AlertDuration.Format(rule.Window), Time(n.At),
            n.FiringSince is { } since ? Time(since) : null, rule.Query,
            EventsLink(publicUrl, rule.Query, n.At - rule.Window, n.At, [.. rule.Signals.Select(s => s.Id)]),
            SignalFilter.Describe(rule.Signals));
    }

    /// <summary><c>2026-12-03 12:00:00 UTC</c>.</summary>
    public static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>
    /// <c>{publicUrl}/events?filter=…&amp;signals=…&amp;from=…&amp;to=…</c>: the events the rule counts (a
    /// <c>select</c>'s <c>where</c>, else the filter itself, narrowed by <paramref name="signalIds"/>). Null if
    /// <paramref name="publicUrl"/> isn't an absolute http(s) URL.
    /// </summary>
    public static string? EventsLink(
        string? publicUrl, string query, DateTimeOffset from, DateTimeOffset to, IReadOnlyCollection<int>? signalIds = null)
    {
        if (string.IsNullOrWhiteSpace(publicUrl) || !Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var root)
            || (root.Scheme != Uri.UriSchemeHttp && root.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var filter = Filter(query);
        var signals = signalIds is { Count: > 0 }
            ? $"signals={string.Join(',', signalIds.Distinct().Order())}&"
            : "";
        var search = (filter is { Length: > 0 } ? $"filter={Uri.EscapeDataString(filter)}&" : "")
            + signals + $"from={Instant(from)}&to={Instant(to)}";
        return $"{root.GetLeftPart(UriPartial.Path).TrimEnd('/')}/events?{search}";
    }

    private static string Instant(DateTimeOffset at) =>
        Uri.EscapeDataString(at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

    private static string? Filter(string query)
    {
        if (!TqlParser.IsAggregate(query))
        {
            return query.Trim();
        }

        try
        {
            return AlertQuery.Parse(query).Where is { } where ? query.Substring(where.Span.Start, where.Span.Length) : null;
        }
        catch (TqlException)
        {
            return null;
        }
    }

    private static string ValueNameOf(string query)
    {
        try
        {
            return AlertQuery.Parse(query).Aggregates[0].ToString();
        }
        catch (TqlException)
        {
            return "value";
        }
    }
}
