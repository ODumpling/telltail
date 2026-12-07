using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TellTail.Alerts;

/// <summary>
/// The title and body templates of the paging and issue channels: text with <c>{{name}}</c> placeholders
/// (<see cref="Placeholders"/>; spaces inside the braces allowed), filled in from the notification. Nothing else is
/// interpreted: values are inserted as text, after the channel's own escaping, and never read as placeholders
/// themselves. A line with placeholders that all come out empty is left out, so <c>Group: {{group.name}}</c> disappears
/// for an ungrouped rule. Unknown placeholders are refused when a channel is saved (<see cref="Validate"/>).
/// </summary>
public static partial class AlertTemplate
{
    /// <summary>The placeholders and what they stand for (as documented).</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> Placeholders =
    [
        ("title", "The rule's title, with the group for a grouped rule (Errors — @Service = checkout)"),
        ("summary", "One line: [FIRING] Errors: count(*) = 4 (count(*) > 3 in 1m)"),
        ("status", "Firing, Still firing, Resolved or Test"),
        ("rule.id", "The rule's id"),
        ("rule.name", "The rule's title"),
        ("rule.query", "The rule's query"),
        ("group.id", "The group's id (stable for its values); empty for an ungrouped rule"),
        ("group.name", "The group in words (@Service = checkout); empty for an ungrouped rule"),
        ("value", "The evaluated value (no value if none); empty for a test"),
        ("threshold", "The rule's threshold"),
        ("expected", "An anomaly rule: the value its baseline expected (120); empty otherwise"),
        ("band", "An anomaly rule: the usual range around the expected value (95 to 145); empty otherwise"),
        ("reason", "A resolve that isn't a recovery: why it resolved (an anomaly series without a baseline to judge it by, or whose baseline learned the level it fired on as normal); empty otherwise"),
        ("condition", "The condition in words (count(*) > 3 in 1m)"),
        ("window", "The rule's window (1m)"),
        ("firingSince", "When the firing started (2026-12-03 12:00:00 UTC); empty for a test"),
        ("at", "When the rule was evaluated"),
        ("link", "The Events page for the rule's events; empty without Alerts:PublicUrl"),
        ("signals", "The signals narrowing the query, in words; empty for none"),
        ("errorGroups", "An error-group rule's groups, one per line (- title (new): link); empty for other rules"),
    ];

    /// <summary>The default title of the paging kinds (PagerDuty, Opsgenie).</summary>
    public const string DefaultPagingTitle = "{{summary}}";

    /// <summary>The default title of the issue kinds (GitHub, Jira).</summary>
    public const string DefaultIssueTitle = "[{{status}}] {{title}}";

    /// <summary>The default body of every kind.</summary>
    public const string DefaultBody =
        "{{status}}: {{title}}\n" +
        "Value: {{value}}\n" +
        "Condition: {{condition}}\n" +
        "Expected: {{expected}} (usual range {{band}})\n" +
        "Resolved because: {{reason}}\n" +
        "Group: {{group.name}}\n" +
        "Firing since: {{firingSince}}\n" +
        "Signals: {{signals}}\n" +
        "Query: {{rule.query}}\n" +
        "Error groups: {{errorGroups}}\n" +
        "Events: {{link}}";

    private static readonly HashSet<string> Names = [.. Placeholders.Select(p => p.Name)];

    // On one line: braces that a line break separates aren't a placeholder.
    [GeneratedRegex(@"\{\{(.*?)\}\}")]
    private static partial Regex Placeholder();

    /// <summary>Null if <paramref name="template"/> uses only known placeholders, else why not.</summary>
    public static string? Validate(string template)
    {
        var unknown = Placeholder().Matches(template)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(name => !Names.Contains(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return unknown.Count == 0
            ? null
            : $"Unknown placeholder{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(n => "{{" + n + "}}"))}; use {string.Join(", ", Names.Select(n => "{{" + n + "}}"))}.";
    }

    /// <summary>
    /// <paramref name="template"/> filled in from <paramref name="message"/>: each value passed through
    /// <paramref name="escape"/> (given the placeholder's name), lines whose placeholders all come out empty left out,
    /// then trimmed.
    /// </summary>
    public static string Render(string template, AlertMessage message, Func<string, string, string>? escape = null)
    {
        var lines = template.ReplaceLineEndings("\n").Split('\n');
        var output = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var placeholders = 0;
            var empty = 0;
            var rendered = Placeholder().Replace(line, m =>
            {
                var name = m.Groups[1].Value.Trim();
                if (!Names.Contains(name))
                {
                    return m.Value;
                }

                placeholders++;
                var value = name == "errorGroups" ? ErrorGroups(message, escape) : Value(name, message);
                if (value.Length == 0)
                {
                    empty++;
                    return "";
                }

                return escape is null || name == "errorGroups" ? value : escape(name, value);
            });
            if (placeholders == 0 || empty < placeholders)
            {
                output.Add(rendered);
            }
        }

        return string.Join('\n', output).Trim();
    }

    /// <summary>
    /// <see cref="Render(string, AlertMessage, Func{string, string, string}?)"/> in at most <paramref name="max"/>
    /// characters: when too long, the values are cut (before <paramref name="escape"/>, shorter each time until it fits)
    /// rather than the result, so an escape sequence or code span is never split.
    /// </summary>
    public static string Render(string template, AlertMessage message, Func<string, string, string> escape, int max)
    {
        var text = Render(template, message, escape);
        for (var limit = max / 2; text.Length > max && limit > 0; limit /= 2)
        {
            text = Render(template, message, (name, value) => escape(name, Truncate(value, limit)));
        }

        // Only the template's own text is left (a template is far shorter than the receivers' limits).
        return Truncate(text, max);
    }

    /// <summary><paramref name="text"/> cut to at most <paramref name="max"/> characters, ending with … when cut.</summary>
    public static string Truncate(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return new StringBuilder(text, 0, cut, max).Append('…').ToString();
    }

    private static string Value(string name, AlertMessage m)
    {
        var n = m.Notification;
        return name switch
        {
            "title" => m.Title,
            "summary" => m.Summary,
            "status" => m.Status,
            "rule.id" => n.Rule.Id.ToString(CultureInfo.InvariantCulture),
            "rule.name" => n.Rule.Title,
            "rule.query" => m.Query,
            "group.id" => n.Group?.Id ?? "",
            "group.name" => m.Group ?? "",
            "value" => m.Value ?? "",
            "threshold" => n.Rule.Threshold.ToString(CultureInfo.InvariantCulture),
            "expected" => m.Expected ?? "",
            "band" => m.Band ?? "",
            "reason" => m.Reason ?? "",
            "condition" => m.Condition,
            "window" => m.Window,
            "firingSince" => m.Kind == AlertNotificationKind.Test ? "" : m.FiringSince ?? "",
            "at" => m.At,
            "link" => m.Link ?? "",
            "signals" => m.Signals ?? "",
            _ => "",
        };
    }

    /// <summary>
    /// <c>{{errorGroups}}</c>: on the lines after it, <c>- title (new): link</c> per group (the fingerprint instead of the
    /// link without <c>Alerts:PublicUrl</c>), then how many more were found; each title through <paramref name="escape"/>
    /// (as <c>title</c>), the links as they are.
    /// </summary>
    private static string ErrorGroups(AlertMessage m, Func<string, string, string>? escape)
    {
        if (m.ErrorGroups is not { Count: > 0 } groups)
        {
            return "";
        }

        var text = new StringBuilder();
        foreach (var g in groups)
        {
            var title = escape is null ? g.Title : escape("title", g.Title);
            text.Append("\n- ").Append(title).Append(" (").Append(g.Status)
                .Append(g.Link is { } link ? $"): {link}" : $", fingerprint {g.Fingerprint})");
        }

        if (m.ErrorGroupsFound > groups.Count)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n- …and {m.ErrorGroupsFound - groups.Count} more");
        }

        return text.ToString();
    }
}
