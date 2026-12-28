using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Core.Templates;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;
using TellTail.Data.Computed;
using TellTail.Data.Dashboards;
using TellTail.Data.Reports;
using TellTail.Data.Rollups;
using TellTail.Data.Signals;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>Which kinds an export holds.</summary>
[Flags]
public enum TemplateKinds
{
    None = 0,
    Signals = 1,
    Dashboards = 2,
    Channels = 4,
    Alerts = 8,
    Rollups = 16,
    Reports = 32,
    All = Signals | Dashboards | Channels | Alerts | Rollups | Reports,
}

/// <param name="DryRun">Work out and check every change, then roll it all back.</param>
/// <param name="CreateOnly">Only create what is missing: objects that exist (by name) are skipped, never updated.</param>
/// <param name="Actor">Who the audit entries name; null: the request's user.</param>
/// <param name="Source">Where the templates came from, for the audit entry (<c>API</c>, a directory).</param>
/// <param name="Manage">
/// A startup apply of the template directory (ignored with <paramref name="CreateOnly"/>): the rollups it declares are
/// marked as managed by it (<see cref="RollupDefinition.ManagedBy"/>), and the managed rollups it no longer declares are
/// deleted, the one change an import makes beyond what it holds.
/// </param>
/// <param name="Alerts">
/// The importer's view of alert rules when an access policy may restrict them (#181): the rules they create or update
/// run as them, and one they can't see is never updated; nor is a signal, channel or dashboard they may not change
/// (<see cref="ReportAccess"/>), nor a report that reads more than they may. Null (a startup import): rules read everything.
/// </param>
/// <param name="Owner">
/// Who the reports an import creates or updates read as: the importer (<see cref="ReportOwner.Server"/> while sign-in is
/// off), as a save in the UI makes them. Null: see <paramref name="OwnersFromTemplate"/>.
/// </param>
/// <param name="OwnersFromTemplate">
/// Without <paramref name="Owner"/>, a startup import (which has no user): a report it creates reads as the template's
/// <see cref="ReportTemplate.Owner"/> when that names an enabled Editor or Admin, else has no owner (and doesn't run while
/// sign-in is on until an Editor saves it); one it updates keeps its owner. Off (and no owner), reports are created
/// without one and updates keep theirs: a template never picks who a report reads as unless asked to here.
/// </param>
public sealed record TemplateImportOptions(
    bool DryRun = false,
    bool CreateOnly = false,
    AuditActor? Actor = null,
    string Source = "API",
    AlertAccess? Alerts = null,
    bool Manage = false,
    ReportOwner? Owner = null,
    bool OwnersFromTemplate = false);

/// <summary>One changed field of an object: its path in the template (<c>filter</c>, <c>panels[1].query</c>) and values (null: none).</summary>
public sealed record TemplateChange(string Field, string? Before, string? After);

/// <summary>
/// What an import does (or would do) with one object of the template.
/// </summary>
/// <param name="Kind"><c>signal</c>, <c>dashboard</c>, <c>channel</c>, <c>alert</c>, <c>rollup</c> or <c>report</c>.</param>
/// <param name="Name">Its title (name for channels), as in the template.</param>
/// <param name="Action">
/// <c>create</c>, <c>update</c>, <c>unchanged</c>, <c>skip</c> (exists, and the import only creates) or <c>delete</c> (a
/// managed rollup the startup template directory no longer declares: <see cref="TemplateImportOptions.Manage"/>); with
/// errors, what it would have been.
/// </param>
/// <param name="Changes">The fields a create sets or an update changes (secrets never appear).</param>
/// <param name="Warnings">Things to do after the import, such as a channel that needs a secret entered.</param>
/// <param name="Errors">Why it can't be imported, by field; none if it can.</param>
public sealed record TemplateItem(
    string Kind,
    string Name,
    string Action,
    IReadOnlyList<TemplateChange> Changes,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, string[]> Errors);

/// <param name="Invalid">Objects with errors (counted in their action too).</param>
/// <param name="Delete">Managed rollups a startup apply deletes (<see cref="TemplateImportOptions.Manage"/>).</param>
public sealed record TemplateSummary(int Create, int Update, int Unchanged, int Skip, int Invalid, int Delete = 0);

/// <summary>
/// The outcome of an import, or the plan of a dry run. <c>Applied</c>: the changes were saved (all of them, in one
/// transaction); never for a dry run or when any object has errors.
/// </summary>
public sealed record TemplateImportResult(bool DryRun, bool CreateOnly, bool Applied, bool Valid, TemplateSummary Summary, IReadOnlyList<TemplateItem> Items);

/// <summary>
/// Exports signals, dashboards, notification channels, alert rules, rollups and scheduled reports as templates
/// (<see cref="TemplateBundle"/>), and
/// imports them: each object is matched by name (ignoring case) and created, updated or left unchanged, in one transaction
/// (all or nothing), with references between them resolved by name. Every change goes through the object's own service,
/// so it is checked exactly as an edit in the UI is. Secrets are never exported; an imported channel keeps the existing
/// one's, and one created without them is reported (and doesn't deliver until an Editor enters them). Imports run one at a
/// time across nodes (<see cref="TemplateGate"/>), so two of them can't both create the same object.
/// </summary>
public sealed partial class TemplateService(
    MetadataDbContext db,
    SignalService signalService,
    DashboardService dashboardService,
    NotificationChannelService channelService,
    AlertRuleService ruleService,
    ReportService reportService,
    RollupService rollupService,
    RollupCatalog rollupCatalog,
    IAuditLog audit,
    TemplateGate gate,
    ILookupNormalizer normalizer,
    IOptions<AuthOptions> auth,
    IOptions<ReportOptions> reportOptions)
{
    private readonly MetadataDbContext _db = db;
    private readonly SignalService _signals = signalService;
    private readonly DashboardService _dashboards = dashboardService;
    private readonly NotificationChannelService _channels = channelService;
    private readonly AlertRuleService _rules = ruleService;
    private readonly ReportService _reports = reportService;
    private readonly RollupService _rollups = rollupService;
    private readonly RollupCatalog _rollupCatalog = rollupCatalog;
    private readonly IAuditLog _audit = audit;
    private readonly TemplateGate _gate = gate;
    private readonly ILookupNormalizer _normalizer = normalizer;
    private readonly IOptions<AuthOptions> _auth = auth;
    private readonly IOptions<ReportOptions> _reportOptions = reportOptions;

    public const string SignalItem = "signal";
    public const string DashboardItem = "dashboard";
    public const string ChannelItem = "channel";
    public const string AlertItem = "alert";
    public const string ReportItem = "report";

    /// <summary>
    /// What a report a startup apply leaves without an owner says while sign-in is on: it reads as nobody, so it fails
    /// (<see cref="ReportRunner"/>) until an Editor saves it.
    /// </summary>
    public const string NeedsOwner = "Needs an owner: it doesn't run until an Editor saves it.";
    public const string RollupItem = "rollup";

    /// <summary>Longest value shown in a change.</summary>
    public const int MaxChangeValueLength = 300;

    /// <summary>
    /// The chosen kinds as a bundle, or the names that more than one object of a kind share (an import matches by name,
    /// so such a template couldn't be imported): <c>signal “Errors” (2)</c>.
    /// </summary>
    public async Task<(TemplateBundle? Bundle, IReadOnlyList<string> Duplicates)> ExportAsync(
        TemplateKinds kinds, AlertAccess? alerts = null, CancellationToken cancellationToken = default)
    {
        var signals = kinds.HasFlag(TemplateKinds.Signals) ? await _db.Signals.AsNoTracking().ToListAsync(cancellationToken) : null;
        var dashboards = kinds.HasFlag(TemplateKinds.Dashboards) ? await _db.Dashboards.AsNoTracking().ToListAsync(cancellationToken) : null;
        var channels = kinds.HasFlag(TemplateKinds.Channels) ? await _db.NotificationChannels.AsNoTracking().ToListAsync(cancellationToken) : null;
        var rules = kinds.HasFlag(TemplateKinds.Alerts)
            ? await _db.AlertRules.AsNoTracking().Include(r => r.Channels).Include(r => r.Signals).AsSplitQuery().ToListAsync(cancellationToken)
            : null;
        if (rules is not null && alerts is not null)
        {
            // Only the rules the exporter may see (#181): which, not what they read (what is exported holds nothing read).
            if (await alerts.VisibleIdsAsync(cancellationToken) is { } visible)
            {
                rules = [.. rules.Where(r => visible.Contains(r.Id))];
            }
        }

        var reports = kinds.HasFlag(TemplateKinds.Reports) ? await _reports.ListAsync(cancellationToken) : null;
        var rollups = kinds.HasFlag(TemplateKinds.Rollups) ? await _db.Rollups.AsNoTracking().ToListAsync(cancellationToken) : null;

        var plugins = channels is null ? null : await PluginNamesAsync(cancellationToken);

        // Among all reports (every Editor sees their titles): one the exporter leaves out still makes the name ambiguous.
        var duplicates = new List<string>();
        Duplicates(SignalItem, signals?.Select(s => s.Title));
        Duplicates(DashboardItem, dashboards?.Select(d => d.Title));
        Duplicates(ChannelItem, channels?.Select(c => c.Name));
        Duplicates(AlertItem, rules?.Select(r => r.Title));
        Duplicates(ReportItem, reports?.Select(r => r.Title));
        Duplicates(RollupItem, rollups?.Select(r => r.Name));
        if (duplicates.Count > 0)
        {
            return (null, duplicates);
        }

        if (reports is not null && alerts is not null && await alerts.Reports.ChangeableIdsAsync(cancellationToken) is { } changeable)
        {
            // Only the reports the exporter could import again (#181): one whose owner reads more isn't theirs to update.
            reports = [.. reports.Where(r => changeable.Contains(r.Id))];
        }

        return (new TemplateBundle(
            signals?.Select(ToTemplate).ToList(),
            dashboards?.Select(ToTemplate).ToList(),
            channels?.Select(c => ToTemplate(c, plugins!)).ToList(),
            rules?.Select(ToTemplate).ToList(),
            rollups?.Select(ToTemplate).ToList(),
            reports?.Select(ToTemplate).ToList()), []);

        void Duplicates(string kind, IEnumerable<string>? names)
        {
            foreach (var group in (names ?? []).GroupBy(n => n.Trim(), TemplateDocuments.NameComparer).Where(g => g.Count() > 1))
            {
                duplicates.Add($"{kind} “{group.Key}” ({group.Count().ToString(CultureInfo.InvariantCulture)})");
            }
        }
    }

    /// <summary>
    /// Creates or updates every object of <paramref name="bundle"/> (signals, then channels, dashboards, alert rules and
    /// rollups and reports, so references resolve to objects created in the same import), in one transaction: saved only
    /// if every object is valid (and not a dry run), else rolled back. Audited per object and once for the import. A
    /// startup apply (<see cref="TemplateImportOptions.Manage"/>) also deletes the managed rollups it no longer declares.
    /// </summary>
    public async Task<TemplateImportResult> ImportAsync(
        TemplateBundle bundle, TemplateImportOptions options, CancellationToken cancellationToken = default)
    {
        await using var held = await _gate.EnterAsync(_db, cancellationToken);

        // Before the first write, and outside the items' savepoints (rolling one back would release it): the saves that
        // use $name join it. Taken only there, with row locks from earlier items held, it could deadlock with a computed
        // field change or a save holding it that waits for one of those rows.
        await using var fieldsLocked = await _db.LockComputedFieldsAsync(cancellationToken);
        var run = new ImportRun(this, options, held.Transaction);
        await run.ImportAsync(bundle, cancellationToken);

        var items = run.Items;
        var valid = items.All(i => i.Errors.Count == 0);
        var applied = valid && !options.DryRun;
        var summary = new TemplateSummary(
            items.Count(i => i.Action == "create"),
            items.Count(i => i.Action == "update"),
            items.Count(i => i.Action == "unchanged"),
            items.Count(i => i.Action == "skip"),
            items.Count(i => i.Errors.Count > 0),
            items.Count(i => i.Action == "delete"));
        if (applied && (options.Actor is null || summary.Create + summary.Update + summary.Delete > 0))
        {
            // An import by hand is always recorded; a startup apply only when it changed something.
            await _audit.RecordAsync(
                AuditActions.TemplateImport,
                new AuditTarget(AuditTargets.Templates, null, options.Source),
                Describe(summary) + (options.CreateOnly ? " (create only)" : ""),
                actor: options.Actor,
                cancellationToken: cancellationToken);
            await held.Transaction.CommitAsync(cancellationToken);
            if (items.Any(i => i.Kind == RollupItem && i.Action is "create" or "update" or "delete"))
            {
                // Queries on this node read the rollups as they are now (other nodes within the catalog's max age).
                _rollupCatalog.Invalidate();
            }
        }
        else
        {
            await held.Transaction.RollbackAsync(cancellationToken);
            _db.ChangeTracker.Clear();
        }

        return new TemplateImportResult(options.DryRun, options.CreateOnly, applied, valid, summary, items);
    }

    /// <summary><c>Created 1, updated 2, unchanged 3, skipped 0</c> (and the deleted and invalid ones, if any).</summary>
    public static string Describe(TemplateSummary summary) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Created {summary.Create}, updated {summary.Update}, unchanged {summary.Unchanged}, skipped {summary.Skip}")
        + (summary.Delete > 0 ? string.Create(CultureInfo.InvariantCulture, $", deleted {summary.Delete}") : "")
        + (summary.Invalid > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {summary.Invalid} invalid") : "");

    private async Task<Dictionary<int, string>> PluginNamesAsync(CancellationToken cancellationToken) =>
        await _db.PluginInstances.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

    public static SignalTemplate ToTemplate(Signal signal) => new(signal.Title, signal.Filter, signal.Group);

    public static DashboardTemplate ToTemplate(Dashboard dashboard) => new(
        dashboard.Title,
        dashboard.TimeRange,
        dashboard.RefreshInterval,
        dashboard.Variables.Count == 0 ? null : [.. dashboard.Variables.Select(ToTemplate)],
        [.. dashboard.Panels.Select(p => new PanelTemplate(p.Title, p.Query, DashboardService.Name(p.Visualization), p.Width, p.Height, ToTemplate(p.Options)))]);

    /// <summary>The variable with what isn't set (no options, no default, false) left out.</summary>
    private static VariableTemplate ToTemplate(DashboardVariable variable) => new(
        variable.Name,
        DashboardService.Name(variable.Kind),
        variable.Label,
        variable.Options.Count == 0 ? null : [.. variable.Options],
        variable.Query,
        variable.Multi ? true : null,
        variable.IncludeAll ? true : null,
        variable.Default.Count == 0 ? null : [.. variable.Default]);

    private static PanelOptionsTemplate? ToTemplate(PanelOptions? options) => options is null
        ? null
        : new(
            options.Donut,
            options.Orientation is { } orientation ? DashboardService.Name(orientation) : null,
            options.Limit,
            options.Min,
            options.Max,
            options.Unit,
            options.Colors.Count == 0 ? null : [.. options.Colors],
            options.Thresholds.Count == 0 ? null : [.. options.Thresholds.Select(t => new ThresholdTemplate(t.Value, t.Color))]);

    private static PanelOptionsInput? ToInput(PanelOptionsTemplate? options) => options is null
        ? null
        : new(
            options.Donut,
            options.Orientation,
            options.Limit,
            options.Min,
            options.Max,
            options.Unit,
            options.Colors,
            options.Thresholds?.Select(t => t is null ? null : new ThresholdInput(t.Value, t.Color)).ToList());

    /// <summary>
    /// The channel without its secrets: the token, the webhook signing secret, and the URL when it is one
    /// (<see cref="UrlIsSecret"/>). <see cref="ChannelTemplate.Secrets"/> names the ones it has.
    /// </summary>
    public static ChannelTemplate ToTemplate(NotificationChannel channel, IReadOnlyDictionary<int, string> plugins)
    {
        var urlIsSecret = UrlIsSecret(channel.Kind, channel.Url);
        var secrets = new List<string>();

        // A channel still waiting for its URL (imported without it) lists it too, so its template imports as it does.
        if (urlIsSecret || NotificationChannelService.MissingSecret(channel) == TemplateFormat.SecretUrl)
        {
            secrets.Add(TemplateFormat.SecretUrl);
        }

        if (!string.IsNullOrEmpty(channel.Secret))
        {
            secrets.Add(TemplateFormat.SecretSigningSecret);
        }

        if (!string.IsNullOrEmpty(channel.Token))
        {
            secrets.Add(TemplateFormat.SecretToken);
        }

        return new ChannelTemplate(
            channel.Name,
            NotificationChannelService.KindName(channel.Kind),
            urlIsSecret ? null : channel.Url,
            channel.Recipients,
            channel.PluginInstanceId is { } id ? plugins.GetValueOrDefault(id, $"#{id.ToString(CultureInfo.InvariantCulture)}") : null,
            channel.Severity,
            channel.Project,
            channel.IssueType,
            channel.Labels,
            channel.Username,
            channel.TitleTemplate,
            channel.BodyTemplate,
            secrets.Count == 0 ? null : secrets);
    }

    /// <summary>
    /// Whether a channel's URL is a secret, never exported nor imported: a webhook's, Slack's and Teams' always (the URL
    /// is, or often holds, the credential, and no rule tells which ones do; they are specific to each environment
    /// anyway). The paging and issue kinds sign in with their token, so theirs is a base URL, a secret only when it
    /// carries a user name or password, a query string or a fragment (where services put keys), or a key in its path
    /// (<see cref="PathHoldsKey"/>).
    /// </summary>
    public static bool UrlIsSecret(ChannelKind kind, string? url) =>
        !string.IsNullOrEmpty(url)
        && (kind is ChannelKind.Webhook or ChannelKind.Slack or ChannelKind.Teams
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 1
            || uri.Fragment.Length > 1
            || PathHoldsKey(url));

    /// <summary>
    /// Whether the path of <paramref name="url"/>, as written (not as <see cref="Uri"/> normalises it, which drops
    /// <c>..</c> and what it undoes) and percent-decoded, holds a piece that looks like a key (<see cref="LooksLikeKey"/>):
    /// the path is cut at every character other than letters, digits, <c>-</c> and <c>_</c>, so a key between dots (a
    /// JWT), after a <c>:</c>, <c>~</c>, <c>+</c> or <c>;key=</c> counts as one. Each segment between <c>/</c> and
    /// <c>\</c> as written is also percent-decoded, cut at every character other than letters, digits and
    /// <c>+ / _ = % -</c>, and each piece checked (<see cref="SegmentLooksLikeKey"/>), so cutting doesn't hide a
    /// standard base64 key (with <c>+</c>, <c>=</c>, and <c>/</c> escaped as <c>%2F</c>), also after a <c>:</c> or
    /// <c>;key=</c>; words joined by escaped spaces stay apart, as a space isn't a key character.
    /// </summary>
    public static bool PathHoldsKey(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal);
        start = start < 0 ? 0 : start + 3;
        var path = url.IndexOfAny(['/', '\\', '?', '#'], start) is var slash and >= 0 ? url[slash..] : "";
        if (path.IndexOfAny(['?', '#']) is var end and >= 0)
        {
            path = path[..end];
        }

        // UnescapeDataString leaves a malformed escape as written, never throws.
        return NotKeyChars().Split(Uri.UnescapeDataString(path)).Any(LooksLikeKey)
            || path.Split('/', '\\').Any(s => NotSegmentKeyChars().Split(Uri.UnescapeDataString(s)).Any(SegmentLooksLikeKey));
    }

    /// <summary>
    /// Whether a piece of a URL path looks like a key, a hash or a UUID: 20 or more letters, digits, <c>-</c> and
    /// <c>_</c> (base64url or hex) mixing letters and digits. Words joined by hyphens, without digits, or a long number
    /// (an id), aren't keys.
    /// </summary>
    public static bool LooksLikeKey(string segment) => KeyLike().IsMatch(segment);

    /// <summary>
    /// As <see cref="LooksLikeKey"/> for a whole, percent-decoded path segment, which may also hold <c>+</c>, <c>/</c>,
    /// <c>=</c> (standard base64; a <c>/</c> only from <c>%2F</c>) and <c>%</c> (an escape left as written).
    /// </summary>
    public static bool SegmentLooksLikeKey(string segment) => SegmentKeyLike().IsMatch(segment);

    [GeneratedRegex("^(?=[^0-9]*[0-9])(?=[^A-Za-z]*[A-Za-z])[A-Za-z0-9_-]{20,}$")]
    private static partial Regex KeyLike();

    [GeneratedRegex("^(?=[^0-9]*[0-9])(?=[^A-Za-z]*[A-Za-z])[A-Za-z0-9+/_=%-]{20,}$")]
    private static partial Regex SegmentKeyLike();

    [GeneratedRegex("[^A-Za-z0-9_-]+")]
    private static partial Regex NotKeyChars();

    [GeneratedRegex("[^A-Za-z0-9+/_=%-]+")]
    private static partial Regex NotSegmentKeyChars();

    public static AlertRuleTemplate ToTemplate(AlertRule rule) => new(
        rule.Title,
        rule.Query,
        AlertCondition.Symbol(rule.Operator),
        rule.Threshold,
        AlertDuration.Format(rule.Window),
        AlertDuration.Format(rule.Interval),
        AlertDuration.Format(rule.SuppressFor),
        rule.Muted,
        rule.Signals.Count == 0 ? null : [.. rule.Signals.Select(s => s.Title).Order(TemplateDocuments.NameComparer)],
        rule.Channels.Count == 0 ? null : [.. rule.Channels.Select(c => c.Name).Order(TemplateDocuments.NameComparer)],
        rule.Kind == AlertRuleKind.ErrorGroups ? "errorGroups" : null,
        rule.ErrorGroupService,
        rule.ErrorGroupEnvironment,
        rule.Condition == AlertConditionKind.Anomaly
            ? new AnomalyTemplate(rule.AnomalySensitivity, AlertCondition.Name(rule.AnomalyDirection), AlertDuration.Format(rule.AnomalyMinHistory), rule.AnomalyMinDeviation)
            : null);

    public static RollupTemplate ToTemplate(RollupDefinition rollup) =>
        new(rollup.Name, rollup.Query, AlertDuration.Format(rollup.Interval), rollup.RetainDays, rollup.Description);

    /// <summary>
    /// A rollup as an import compares it: its template, and <c>Managed</c> (true, or null: not) so that a startup apply
    /// that marks one as managed is an update.
    /// </summary>
    private sealed record RollupState(string Name, string Query, string Interval, int? RetainDays, string? Description, bool? Managed);

    private static RollupState State(RollupDefinition rollup)
    {
        var template = ToTemplate(rollup);
        return new(template.Name, template.Query, template.Interval, template.RetainDays, template.Description, rollup.ManagedBy is null ? null : true);
    }

    /// <summary>
    /// The report with its dashboard, signals and channels by name (loaded with it), what is empty left out, and
    /// <c>enabled</c> only when it is off. Never its run state.
    /// </summary>
    public static ReportTemplate ToTemplate(Report report) => new(
        report.Title,
        ReportService.KindName(report.Kind),
        report.Dashboard?.Title,
        report.Variables.Count == 0 ? null : report.Variables.ToDictionary(v => v.Key, v => (IReadOnlyList<string>)[.. v.Value], StringComparer.Ordinal),
        string.IsNullOrEmpty(report.Query) ? null : report.Query,
        report.Signals.Count == 0 ? null : [.. report.Signals.Select(s => s.Title).Order(TemplateDocuments.NameComparer)],
        ReportService.FormatName(report.Format),
        report.Cron,
        report.IntervalMinutes,
        report.TimeZone,
        report.TimeRange,
        report.Recipients,
        report.Channels.Count == 0 ? null : [.. report.Channels.Select(c => c.Name).Order(TemplateDocuments.NameComparer)],
        report.Enabled ? null : false,
        report.OwnerName);

    /// <summary>
    /// The fields that differ between two templates of one object (<paramref name="before"/> null: a create, every field
    /// set), by path: objects and lists of objects are walked (<c>panels[1].query</c>), lists of names joined (as JSON
    /// if a name has a comma, so different lists never read the same). An empty list is none, as when left out, except
    /// a report's variable values: [] there is All, not the default. Values are cut to <see cref="MaxChangeValueLength"/>.
    /// A channel's <c>secrets</c> are left out (they are warnings).
    /// </summary>
    public static IReadOnlyList<TemplateChange> Diff<T>(T? before, T after)
        where T : class
    {
        var valueLists = typeof(T) == typeof(ReportTemplate) ? "variables." : null;
        var old = before is null ? [] : Flatten(JsonSerializer.SerializeToNode(before, TemplateDocuments.Options), valueLists);
        var current = Flatten(JsonSerializer.SerializeToNode(after, TemplateDocuments.Options), valueLists);

        return [.. current.Keys.Union(old.Keys)
            .Where(k => k != "secrets" && old.GetValueOrDefault(k) != current.GetValueOrDefault(k))
            .Select(k => new TemplateChange(k, Cut(old.GetValueOrDefault(k)), Cut(current.GetValueOrDefault(k))))];
    }

    private static string? Cut(string? value) =>
        value is null || value.Length <= MaxChangeValueLength ? value : value[..(MaxChangeValueLength - 1)] + "…";

    private static Dictionary<string, string> Flatten(JsonNode? node, string? valueLists)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        Walk(node, "");
        return values;

        void Walk(JsonNode? value, string path)
        {
            switch (value)
            {
                case null:
                    break;
                case JsonObject obj:
                    foreach (var (name, child) in obj)
                    {
                        Walk(child, path.Length == 0 ? name : $"{path}.{name}");
                    }

                    break;
                case JsonArray array when array.Any(i => i is JsonObject):
                    for (var i = 0; i < array.Count; i++)
                    {
                        Walk(array[i], $"{path}[{i.ToString(CultureInfo.InvariantCulture)}]");
                    }

                    break;
                case JsonArray { Count: 0 }:
                    if (valueLists is not null && path.StartsWith(valueLists, StringComparison.Ordinal))
                    {
                        values[path] = "[]";
                    }

                    break;
                case JsonArray array:
                    var items = array.Select(Text).ToList();
                    values[path] = items.Any(i => i.Length == 0 || i.Contains(',', StringComparison.Ordinal) || i.StartsWith('['))
                        ? $"[{string.Join(", ", array.Select(i => i?.ToJsonString(TemplateDocuments.Options) ?? "null"))}]"
                        : string.Join(", ", items);
                    break;
                default:
                    values[path] = Text(value);
                    break;
            }
        }

        static string Text(JsonNode? value) =>
            value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value?.ToJsonString(TemplateDocuments.Options) ?? "";
    }

    /// <summary>One import: the items so far and the names each kind ended up with.</summary>
    private sealed class ImportRun(TemplateService service, TemplateImportOptions options, IDbContextTransaction transaction)
    {
        private readonly MetadataDbContext _db = service._db;

        public List<TemplateItem> Items { get; } = [];

        /// <summary>Names (per kind) of template objects that couldn't be imported: references to them say so.</summary>
        private readonly HashSet<string> _failedSignals = new(TemplateDocuments.NameComparer);
        private readonly HashSet<string> _failedChannels = new(TemplateDocuments.NameComparer);
        private readonly HashSet<string> _failedDashboards = new(TemplateDocuments.NameComparer);

        private int _savepoint;

        public async Task ImportAsync(TemplateBundle bundle, CancellationToken cancellationToken)
        {
            var signals = bundle.Signals ?? [];
            var channels = bundle.Channels ?? [];
            var dashboards = bundle.Dashboards ?? [];
            var alerts = bundle.Alerts ?? [];
            var reports = bundle.Reports ?? [];
            var rollups = bundle.Rollups ?? [];

            // Names are matched trimmed (as the services save them), against the server's objects and those this import
            // created so far (added to the lists as they are created).
            var existingSignals = await _db.Signals.AsNoTracking().ToListAsync(cancellationToken);
            var signalDuplicates = Duplicated(signals.Select(s => s.Title));
            var groupSpellings = GroupSpellings(signals);
            foreach (var template in signals)
            {
                var error = signalDuplicates.Contains(template.Title.Trim())
                    ? (Field: "title", Message: "Another signal in the template has this title.")
                    : SignalFilter.NormalizeGroup(template.Group) is { } group && groupSpellings.TryGetValue(group, out var spellings)
                        ? (Field: "group", Message: $"Signals in the template spell this group {spellings}: spell it one way (the group takes one spelling).")
                        : default((string Field, string Message)?);
                if (!await ImportSignalAsync(template, existingSignals, error, cancellationToken))
                {
                    _failedSignals.Add(template.Title.Trim());
                }
            }

            var existingChannels = await _db.NotificationChannels.AsNoTracking().ToListAsync(cancellationToken);
            var plugins = await _db.PluginInstances.AsNoTracking().ToListAsync(cancellationToken);
            var channelDuplicates = Duplicated(channels.Select(c => c.Name));
            foreach (var template in channels)
            {
                var error = channelDuplicates.Contains(template.Name.Trim()) ? "Another channel in the template has this name." : null;
                if (!await ImportChannelAsync(template, existingChannels, plugins, error, cancellationToken))
                {
                    _failedChannels.Add(template.Name.Trim());
                }
            }

            var existingDashboards = await _db.Dashboards.AsNoTracking().ToListAsync(cancellationToken);
            var dashboardDuplicates = Duplicated(dashboards.Select(d => d.Title));
            foreach (var template in dashboards)
            {
                var error = dashboardDuplicates.Contains(template.Title.Trim()) ? "Another dashboard in the template has this title." : null;
                if (!await ImportDashboardAsync(template, existingDashboards, error, cancellationToken))
                {
                    _failedDashboards.Add(template.Title.Trim());
                }
            }

            // Signals and channels as they are now, in this import's transaction (with the ones it created).
            var signalNames = (await _db.Signals.AsNoTracking().Select(s => new { s.Id, s.Title }).ToListAsync(cancellationToken))
                .Select(s => (s.Id, Name: s.Title)).ToList();
            var channelNames = (await _db.NotificationChannels.AsNoTracking().Select(c => new { c.Id, c.Name }).ToListAsync(cancellationToken))
                .Select(c => (c.Id, c.Name)).ToList();
            var existingRules = await _db.AlertRules.AsNoTracking().ToListAsync(cancellationToken);
            var ruleDuplicates = Duplicated(alerts.Select(a => a.Title));
            foreach (var template in alerts)
            {
                var error = ruleDuplicates.Contains(template.Title.Trim()) ? "Another alert rule in the template has this title." : null;
                await ImportRuleAsync(template, existingRules, signalNames, channelNames, error, cancellationToken);
            }

            // The managed rollups no longer declared go first, so ones declared in their place fit within the most there are.
            if (Manages)
            {
                await DeleteUndeclaredRollupsAsync(rollups, cancellationToken);
            }

            var existingRollups = await _db.Rollups.AsNoTracking().ToListAsync(cancellationToken);
            var rollupDuplicates = Duplicated(rollups.Select(r => r.Name));
            foreach (var template in rollups)
            {
                var error = rollupDuplicates.Contains(template.Name.Trim()) ? "Another rollup in the template has this name." : null;
                await ImportRollupAsync(template, existingRollups, error, cancellationToken);
            }

            if (reports.Count == 0)
            {
                return;
            }

            var dashboardNames = (await _db.Dashboards.AsNoTracking().Select(d => new { d.Id, d.Title }).ToListAsync(cancellationToken))
                .Select(d => (d.Id, Name: d.Title)).ToList();
            var existingReports = await _db.Reports.AsNoTracking().ToListAsync(cancellationToken);
            var reportDuplicates = Duplicated(reports.Select(r => r.Title));
            foreach (var template in reports)
            {
                var error = reportDuplicates.Contains(template.Title.Trim()) ? "Another report in the template has this title." : null;
                await ImportReportAsync(template, existingReports, dashboardNames, signalNames, channelNames, error, cancellationToken);
            }
        }

        /// <summary>
        /// A startup apply of the template directory that may change what exists (<see cref="TemplateImportOptions.Manage"/>
        /// without <see cref="TemplateImportOptions.CreateOnly"/>): it marks the rollups it declares as managed by it, and
        /// deletes the managed ones it no longer declares.
        /// </summary>
        private bool Manages => options.Manage && !options.CreateOnly;

        /// <summary>
        /// Deletes the rollups marked as managed by the template directory that it no longer declares (by name, as
        /// rollups are matched), audited as the import's actor. Their buckets are deleted by the leader's next pass.
        /// </summary>
        private async Task DeleteUndeclaredRollupsAsync(IReadOnlyList<RollupTemplate> declared, CancellationToken cancellationToken)
        {
            var names = declared.Select(r => r.Name.Trim()).ToHashSet(TemplateDocuments.NameComparer);
            var managed = await _db.Rollups.AsNoTracking()
                .Where(r => r.ManagedBy == RollupDefinition.ManagedByTemplates)
                .OrderBy(r => r.Id)
                .ToListAsync(cancellationToken);
            foreach (var rollup in managed.Where(r => !names.Contains(r.Name.Trim())))
            {
                var deleted = (await service._rollups.DeleteAsync(rollup.Id, cancellationToken)).Rollup;
                _db.ChangeTracker.Clear();
                if (deleted is null)
                {
                    // Deleted meanwhile.
                    continue;
                }

                if (!options.DryRun)
                {
                    await service._audit.RecordAsync(
                        AuditActions.RollupDelete,
                        new AuditTarget(AuditTargets.Rollup, deleted.Id.ToString(CultureInfo.InvariantCulture), deleted.Name),
                        "No longer declared by the template directory",
                        actor: options.Actor,
                        cancellationToken: cancellationToken);
                }

                Items.Add(new TemplateItem(RollupItem, deleted.Name, "delete", [], [], new Dictionary<string, string[]>()));
            }
        }

        private async Task<bool> ImportRollupAsync(RollupTemplate template, List<RollupDefinition> existing, string? error, CancellationToken cancellationToken)
        {
            var (match, ambiguous) = Match(existing, r => r.Name, template.Name, "rollups");
            if ((error ?? ambiguous) is { } problem)
            {
                return Fail(RollupItem, template.Name, match, "name", problem);
            }

            var input = new RollupInput(template.Name, template.Query, template.Interval, template.RetainDays, template.Description);
            var managedBy = Manages ? RollupDefinition.ManagedByTemplates : null;
            return await ApplyAsync<RollupState>(
                RollupItem,
                template.Name,
                match,
                AuditTargets.Rollup,
                match is null ? AuditActions.RollupCreate : AuditActions.RollupUpdate,
                async () =>
                {
                    var change = match is null
                        ? await service._rollups.CreateAsync(input, managedBy, cancellationToken)
                        : await service._rollups.UpdateAsync(match.Id, input, managedBy, cancellationToken);
                    var errors = change.Errors
                        ?? (change.Conflict is { } conflict
                            ? new() { ["name"] = [conflict] }
                            : change.Rollup is null ? new Dictionary<string, string[]> { ["name"] = ["It was deleted meanwhile; import again."] } : null);
                    if (change.Rollup is not { } saved)
                    {
                        return new Applied<RollupState>(null, null, null, null, errors);
                    }

                    if (match is null)
                    {
                        existing.Add(saved);
                    }

                    // A new data key: what its buckets hold changed (its query or interval), so they are built again.
                    var rebuilt = change.Before is { } before && before.DataKey != saved.DataKey;
                    return new Applied<RollupState>(
                        change.Before is null ? null : State(change.Before),
                        State(saved),
                        saved.Id,
                        saved.Name,
                        errors,
                        rebuilt ? ["Its query or interval changes what its buckets hold: its buckets are built again (until then, queries read the events)."] : null,
                        rebuilt ? "Buckets built again" : null);
                },
                cancellationToken);
        }

        /// <summary>The names (trimmed) that several objects of the template share.</summary>
        private static HashSet<string> Duplicated(IEnumerable<string> names) =>
            names.GroupBy(n => n.Trim(), TemplateDocuments.NameComparer).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(TemplateDocuments.NameComparer);

        /// <summary>
        /// The groups the template's signals spell in more than one way (<c>“Level” and “level”</c>, by group): a group
        /// has one spelling, and which one the import left would depend on the order of the signals.
        /// </summary>
        private static Dictionary<string, string> GroupSpellings(IEnumerable<SignalTemplate> signals) =>
            signals.Select(s => SignalFilter.NormalizeGroup(s.Group)).OfType<string>()
                .GroupBy(g => g, SignalFilter.GroupComparer)
                .Select(g => g.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList())
                .Where(spellings => spellings.Count > 1)
                .ToDictionary(
                    spellings => spellings[0],
                    spellings => string.Join(" and ", spellings.Select(s => $"“{s}”")),
                    SignalFilter.GroupComparer);

        /// <summary>The existing object with <paramref name="name"/>; an error if several have it.</summary>
        private static (T? Match, string? Error) Match<T>(IEnumerable<T> existing, Func<T, string> name, string target, string noun)
            where T : class
        {
            var matches = existing.Where(e => TemplateDocuments.NameComparer.Equals(name(e).Trim(), target.Trim())).Take(2).ToList();
            return matches.Count > 1
                ? (null, $"Several {noun} on this server are named “{target.Trim()}”: rename all but one, then import again.")
                : (matches.SingleOrDefault(), null);
        }

        private async Task<bool> ImportSignalAsync(
            SignalTemplate template, List<Signal> existing, (string Field, string Message)? error, CancellationToken cancellationToken)
        {
            var (match, ambiguous) = Match(existing, s => s.Title, template.Title, "signals");
            if ((ambiguous is null ? error : ("title", ambiguous)) is var (field, problem))
            {
                return Fail(SignalItem, template.Title, match, field, problem);
            }

            if (match is not null && !options.CreateOnly && options.Alerts is { } alerts && !await alerts.MayChangeSignalAsync(match.Id, cancellationToken))
            {
                // Not one they may change (rules they can't see read through it): another title creates their own.
                return Fail(SignalItem, template.Title, match, "title", "Alert rules or reports that read what an access policy keeps from you use a signal with this title: give yours another title.");
            }

            var input = new SignalInput(template.Title, template.Filter, template.Group);
            return await ApplyAsync<SignalTemplate>(
                SignalItem,
                template.Title,
                match,
                AuditTargets.Signal,
                match is null ? AuditActions.SignalCreate : AuditActions.SignalUpdate,
                async () =>
                {
                    if (match is null)
                    {
                        var (created, errors) = await service._signals.CreateAsync(input, cancellationToken);
                        if (created is null)
                        {
                            return new Applied<SignalTemplate>(null, null, null, null, errors);
                        }

                        // A new signal takes the spelling of a group that exists but for case; the template's wins, as
                        // on update (or the next apply would re-spell the group): saved again with it, the group is
                        // re-spelled as an edit in the UI does. Not in a create-only import, which leaves the signals
                        // that exist as they are (and skips this one the next time).
                        GroupRename? respelled = null;
                        if (!options.CreateOnly && created.Group is { } group && SignalFilter.NormalizeGroup(template.Group) is { } spelling && group != spelling)
                        {
                            (_, var resaved, var respellErrors, respelled) = await service._signals.UpdateAsync(created.Id, input, cancellationToken);
                            if (resaved is null)
                            {
                                return new Applied<SignalTemplate>(null, null, null, null, respellErrors ?? Gone(resaved));
                            }

                            created = resaved;
                        }

                        existing.Add(created);
                        return Renamed(new Applied<SignalTemplate>(null, ToTemplate(created), created.Id, created.Title, null), respelled);
                    }

                    var (before, saved, updateErrors, renamed) = await service._signals.UpdateAsync(match.Id, input, cancellationToken);
                    return Renamed(
                        new Applied<SignalTemplate>(
                            before is null ? null : ToTemplate(before),
                            saved is null ? null : ToTemplate(saved),
                            saved?.Id,
                            saved?.Title,
                            updateErrors ?? Gone(saved)),
                        renamed);
                },
                cancellationToken);

            // Changing only the case of the signal's group re-spells the whole group, as an edit in the UI does: the plan
            // says so, and the audit entry as the UI's does.
            static Applied<SignalTemplate> Renamed(Applied<SignalTemplate> applied, GroupRename? renamed)
            {
                if (renamed is null || renamed.From == renamed.To)
                {
                    return applied;
                }

                var rename = $"Renamed group {renamed.From} → {renamed.To} ({renamed.Count.ToString(CultureInfo.InvariantCulture)} signals)";
                return applied with { Warnings = [$"{rename}: the other signals in it take the new spelling."], AuditNote = rename };
            }
        }

        private async Task<bool> ImportDashboardAsync(DashboardTemplate template, List<Dashboard> existing, string? error, CancellationToken cancellationToken)
        {
            var (match, ambiguous) = Match(existing, d => d.Title, template.Title, "dashboards");
            if ((error ?? ambiguous) is { } problem)
            {
                return Fail(DashboardItem, template.Title, match, "title", problem);
            }

            if (match is not null && !options.CreateOnly && options.Alerts is { } access && !await access.Reports.MayChangeDashboardAsync(match.Id, cancellationToken))
            {
                return Fail(DashboardItem, template.Title, match, "title", "Reports that read what an access policy keeps from you show a dashboard with this title: give yours another title.");
            }

            var input = new DashboardInput(
                template.Title,
                template.TimeRange,
                template.RefreshInterval,
                template.Panels?.Select(p => p is null ? null : new PanelInput(p.Title, p.Query, p.Visualization, p.Width, p.Height, ToInput(p.Options))).ToList() ?? [],
                Variables: template.Variables?.Select(v => v is null ? null : new VariableInput(v.Name, v.Kind, v.Label, v.Options, v.Query, v.Multi, v.IncludeAll, v.Default)).ToList() ?? []);
            return await ApplyAsync<DashboardTemplate>(
                DashboardItem,
                template.Title,
                match,
                AuditTargets.Dashboard,
                match is null ? AuditActions.DashboardCreate : AuditActions.DashboardUpdate,
                async () =>
                {
                    if (match is null)
                    {
                        var (created, errors) = await service._dashboards.CreateAsync(input, cancellationToken);
                        if (created is not null)
                        {
                            existing.Add(created);
                        }

                        return new Applied<DashboardTemplate>(null, created is null ? null : ToTemplate(created), created?.Id, created?.Title, errors);
                    }

                    var (before, saved, updateErrors, conflict) = await service._dashboards.UpdateAsync(match.Id, input, cancellationToken);
                    if (conflict)
                    {
                        updateErrors = new() { ["title"] = ["The dashboard was saved meanwhile; import again."] };
                    }

                    return new Applied<DashboardTemplate>(
                        before is null ? null : ToTemplate(before), saved is null ? null : ToTemplate(saved), saved?.Id, saved?.Title, updateErrors ?? Gone(saved));
                },
                cancellationToken);
        }

        private async Task<bool> ImportChannelAsync(
            ChannelTemplate template, List<NotificationChannel> existing, List<Data.Plugins.PluginInstance> plugins, string? error, CancellationToken cancellationToken)
        {
            // An empty or blank URL is no URL: the existing one is kept when it is a secret, and Jira asks for its site.
            // Any other is trimmed, as the channel service stores it, so the checks see the stored value.
            if (template.Url is not null)
            {
                template = template with { Url = string.IsNullOrWhiteSpace(template.Url) ? null : template.Url.Trim() };
            }

            var (match, ambiguous) = Match(existing, c => c.Name, template.Name, "channels");
            var errors = new Dictionary<string, string[]>();
            if ((error ?? ambiguous) is { } problem)
            {
                errors["name"] = [problem];
            }
            else if (match is not null && !options.CreateOnly && options.Alerts is { } alerts && !await alerts.MayChangeChannelAsync(match.Id, cancellationToken))
            {
                // Not one they may change (it notifies rules that read what they can't): another name creates their own.
                errors["name"] = ["A channel with this name notifies alert rules an access policy keeps from you, or gets other users' reports: give yours another name."];
            }

            if (template.Secrets?.FirstOrDefault(s => s is not (TemplateFormat.SecretUrl or TemplateFormat.SecretSigningSecret or TemplateFormat.SecretToken)) is { } unknown)
            {
                errors["secrets"] = [$"Unknown secret “{unknown}”: list url, secret or token (their values are never in a template)."];
            }

            var kind = NotificationChannelService.ParseKind(template.Kind);
            int? pluginId = null;
            if (kind == ChannelKind.Plugin)
            {
                var named = plugins.Where(p => TemplateDocuments.NameComparer.Equals(p.Name.Trim(), template.Plugin?.Trim())).ToList();
                if (named.Count == 1)
                {
                    pluginId = named[0].Id;
                }
                else
                {
                    errors["plugin"] = [string.IsNullOrWhiteSpace(template.Plugin)
                        ? "Name the plugin instance that delivers."
                        : named.Count > 1
                            ? $"Several plugin instances on this server are named “{template.Plugin.Trim()}”: an Admin renames all but one under Settings → Plugins."
                            : $"No plugin instance on this server is named “{template.Plugin.Trim()}”: an Admin sets it up under Settings → Plugins first."];
                }
            }

            // A template never sets a secret, and a URL can be one.
            if (kind is { } urlKind && UrlIsSecret(urlKind, template.Url))
            {
                errors["url"] = [urlKind switch
                {
                    ChannelKind.Slack or ChannelKind.Teams =>
                        "The URL is this channel's key, and templates never hold secrets: leave it out, list \"url\" in secrets, and enter it under Alerts → Channels.",
                    ChannelKind.Webhook =>
                        "A webhook's URL is a secret (it often holds a key), and templates never hold secrets: leave it out, list \"url\" in secrets, and enter it under Alerts → Channels.",
                    _ => "This URL holds a secret (a user name or password, a query string, a fragment or a key in its path), and templates never do: leave it out, list \"url\" in secrets, and enter it under Alerts → Channels.",
                }];
            }
            else if (!string.IsNullOrEmpty(template.Url) && template.Secrets?.Contains(TemplateFormat.SecretUrl) == true && !errors.ContainsKey("secrets"))
            {
                errors["secrets"] = ["The template sets url and lists it as a secret: leave one out (a secret URL is never in a template)."];
            }
            else if (kind == ChannelKind.Jira && string.IsNullOrWhiteSpace(template.Url)
                && template.Secrets?.Contains(TemplateFormat.SecretUrl) != true && !errors.ContainsKey("secrets"))
            {
                // Jira needs its site: only a template listing it as a secret may leave it out (kept on update, needed
                // on create), so one that just forgets it never clears a working channel's site and token.
                errors["url"] = ["Enter your Jira site's address, such as https://example.atlassian.net, or list \"url\" in secrets."];
            }

            if (errors.Count > 0)
            {
                Items.Add(new TemplateItem(ChannelItem, template.Name, match is null ? "create" : "update", [], [], errors));
                return false;
            }

            // Secrets stay as they are on this server: the URL when the template leaves it out and it is a secret there
            // (webhook, Slack, Teams, a URL holding a key) or the template lists it as one, the signing secret, and the token (kept
            // by the channel service only while the kind and the address it is sent to stay the same).
            var sameKind = match is not null && match.Kind == kind;
            var url = template.Url
                ?? (sameKind && (UrlIsSecret(match!.Kind, match.Url) || template.Secrets?.Contains(TemplateFormat.SecretUrl) == true) ? match!.Url : null);
            var input = new NotificationChannelInput(
                template.Name,
                template.Kind,
                url,
                sameKind && kind == ChannelKind.Webhook ? match!.Secret : null,
                template.Recipients,
                pluginId,
                Token: null,
                template.Severity,
                template.Project,
                template.IssueType,
                template.Labels,
                template.Username,
                template.TitleTemplate,
                template.BodyTemplate);
            var pluginNames = plugins.ToDictionary(p => p.Id, p => p.Name);
            return await ApplyAsync<ChannelTemplate>(
                ChannelItem,
                template.Name,
                match,
                AuditTargets.Channel,
                match is null ? AuditActions.ChannelCreate : AuditActions.ChannelUpdate,
                async () =>
                {
                    NotificationChannel? before = null, saved;
                    IReadOnlyDictionary<string, string[]>? saveErrors;
                    if (match is null)
                    {
                        (saved, saveErrors) = await service._channels.CreateAsync(input, secretsOptional: true, cancellationToken);
                        if (saved is not null)
                        {
                            existing.Add(saved);
                        }
                    }
                    else
                    {
                        var changedBy = options.Alerts is null ? null : await options.Alerts.ChangedByAsync(cancellationToken);
                        (before, saved, saveErrors) = await service._channels.UpdateAsync(match.Id, input, secretsOptional: true, changedBy, cancellationToken);
                        saveErrors ??= saved is null ? Gone<object>(null) : null;
                    }

                    var warnings = new List<string>();
                    if (saved is not null)
                    {
                        if (NotificationChannelService.MissingSecret(saved) is { } missing)
                        {
                            warnings.Add(missing == TemplateFormat.SecretUrl
                                ? NotificationChannelService.UsesToken(saved.Kind) && string.IsNullOrEmpty(saved.Token)
                                    ? "Needs its URL and token (secrets, never in templates): enter them under Alerts → Channels; until then it doesn't deliver."
                                    : "Needs its URL (a secret, never in templates): enter it under Alerts → Channels; until then it doesn't deliver."
                                : before?.Token is not null
                                    ? "Needs its token again (it now sends somewhere else): enter it under Alerts → Channels; until then it doesn't deliver."
                                    : "Needs its token (never in templates): enter it under Alerts → Channels; until then it doesn't deliver.");
                        }

                        // No URL means the service's public address: the template's own address was left out as a
                        // secret, so once a token is entered alerts would go there instead (not persisted as a flag: the
                        // Editor entering the token sees the URL field next to it). Said when the channel is created or
                        // loses its URL, not on every apply that leaves it without one.
                        if (saved.Url is null && (before is null || before.Url is not null) && template.Secrets?.Contains(TemplateFormat.SecretUrl) == true
                            && saved.Kind is ChannelKind.PagerDuty or ChannelKind.Opsgenie or ChannelKind.GitHub)
                        {
                            var serviceName = saved.Kind switch
                            {
                                ChannelKind.PagerDuty => "PagerDuty",
                                ChannelKind.Opsgenie => "Opsgenie",
                                _ => "GitHub",
                            };
                            warnings.Add($"Needs its URL: the template's address was a secret; enter it with the token under Alerts → Channels, or the channel sends to {serviceName}'s default address ({NotificationChannelService.ApiUrl(saved.Kind, null)}).");
                        }

                        if (saved.Kind == ChannelKind.Webhook && string.IsNullOrEmpty(saved.Secret)
                            && template.Secrets?.Contains(TemplateFormat.SecretSigningSecret) == true)
                        {
                            warnings.Add("Was signed where it was exported: enter its signing secret under Alerts → Channels; until then deliveries are unsigned.");
                        }
                    }

                    return new Applied<ChannelTemplate>(
                        before is null ? null : ToTemplate(before, pluginNames),
                        saved is null ? null : ToTemplate(saved, pluginNames),
                        saved?.Id,
                        saved?.Name,
                        saveErrors is null ? null : Rename(saveErrors, ("pluginInstanceId", "plugin")),
                        warnings);
                },
                cancellationToken);
        }

        private async Task<bool> ImportRuleAsync(
            AlertRuleTemplate template,
            List<AlertRule> existing,
            IReadOnlyList<(int Id, string Name)> signalNames,
            IReadOnlyList<(int Id, string Name)> channelNames,
            string? error,
            CancellationToken cancellationToken)
        {
            var (match, ambiguous) = Match(existing, r => r.Title, template.Title, "alert rules");
            var errors = new Dictionary<string, string[]>();
            if ((error ?? ambiguous) is { } problem)
            {
                errors["title"] = [problem];
            }

            var alerts = options.Alerts;
            if (alerts is not null && match is not null && !options.CreateOnly && !errors.ContainsKey("title") && await alerts.VisibleIdsAsync(cancellationToken) is { } visible && !visible.Contains(match.Id))
            {
                // Not one they may change (it reads what they can't): another title creates their own.
                errors["title"] = ["An alert rule with this title reads what an access policy keeps from you: give yours another title."];
            }

            var runAs = alerts is null ? null : await alerts.RunAsAsync(cancellationToken);

            var signalIds = Resolve(template.Signals, "signals", _failedSignals, "signal", signalNames, errors);
            var channelIds = Resolve(template.Channels, "channels", _failedChannels, "channel", channelNames, errors);
            if (errors.Count > 0)
            {
                Items.Add(new TemplateItem(AlertItem, template.Title, match is null ? "create" : "update", [], [], errors));
                return false;
            }

            // Muting is operational state (on-call mutes a noisy rule): a template sets it only on the rules it creates,
            // and an update keeps the server's.
            var input = new AlertRuleInput(
                template.Title,
                template.Query,
                template.Operator,
                template.Threshold,
                template.Window,
                template.Interval,
                template.SuppressFor ?? "0s",
                match?.Muted ?? template.Muted,
                channelIds,
                signalIds,
                template.Kind,
                template.Service,
                template.Environment,
                template.Anomaly is { } anomaly ? new AlertAnomalyInput(anomaly.Sensitivity, anomaly.Direction, anomaly.MinHistory, anomaly.MinDeviation) : null);
            return await ApplyAsync<AlertRuleTemplate>(
                AlertItem,
                template.Title,
                match,
                AuditTargets.Alert,
                match is null ? AuditActions.AlertCreate : AuditActions.AlertUpdate,
                async () =>
                {
                    AlertRule? before = null, saved;
                    AlertRuleErrors? saveErrors;
                    if (match is null)
                    {
                        (saved, saveErrors) = await service._rules.CreateAsync(input, runAs, cancellationToken);
                        if (saved is not null)
                        {
                            existing.Add(saved);
                        }
                    }
                    else
                    {
                        (before, saved, saveErrors) = await service._rules.UpdateAsync(match.Id, input, runAs, cancellationToken);
                    }

                    // The rule as saved, with its signals' and channels' names.
                    var after = saved is null ? null : await service._rules.GetAsync(saved.Id, cancellationToken);
                    var ruleErrors = saveErrors is null ? Gone(after) : Rename(saveErrors.Errors, ("channelIds", "channels"), ("signalIds", "signals"));
                    return new Applied<AlertRuleTemplate>(before is null ? null : ToTemplate(before), after is null ? null : ToTemplate(after), after?.Id, after?.Title, ruleErrors);
                },
                cancellationToken);
        }

        private async Task<bool> ImportReportAsync(
            ReportTemplate template,
            List<Report> existing,
            IReadOnlyList<(int Id, string Name)> dashboardNames,
            IReadOnlyList<(int Id, string Name)> signalNames,
            IReadOnlyList<(int Id, string Name)> channelNames,
            string? error,
            CancellationToken cancellationToken)
        {
            var (match, ambiguous) = Match(existing, r => r.Title, template.Title, "reports");
            var errors = new Dictionary<string, string[]>();
            if ((error ?? ambiguous) is { } problem)
            {
                errors["title"] = [problem];
            }

            if (options.Alerts is { } access && match is not null && !options.CreateOnly && !errors.ContainsKey("title")
                && !await access.Reports.MayChangeReportAsync(match.Id, cancellationToken))
            {
                // Saved, it would read as them; but one they can't update shouldn't be taken over: another title creates theirs.
                errors["title"] = ["A report with this title reads what an access policy keeps from you: give yours another title."];
            }

            // What belongs to the other kind is refused, not dropped: the report would differ from its template.
            var kind = template.Kind?.Trim().ToLowerInvariant();
            if (kind == "query")
            {
                if (template.Dashboard is not null)
                {
                    errors["dashboard"] = ["A query report has no dashboard: leave it out."];
                }

                if (template.Variables is not null)
                {
                    errors["variables"] = ["Only a dashboard report has variables: leave them out."];
                }
            }
            else if (kind == "dashboard")
            {
                if (template.Query is not null)
                {
                    errors["query"] = ["A dashboard report has no query: leave it out."];
                }

                if (template.Signals is not null)
                {
                    errors["signals"] = ["Only a query report has signals: leave them out."];
                }
            }

            int? dashboardId = null;
            if (kind == "dashboard" && template.Dashboard is not null && !errors.ContainsKey("dashboard"))
            {
                dashboardId = Resolve([template.Dashboard], "dashboard", _failedDashboards, "dashboard", dashboardNames, errors) is [var id] ? id : null;
            }

            var signalIds = kind == "query" ? Resolve(template.Signals, "signals", _failedSignals, "signal", signalNames, errors) : null;
            var channelIds = Resolve(template.Channels, "channels", _failedChannels, "channel", channelNames, errors);
            if (errors.Count > 0)
            {
                Items.Add(new TemplateItem(ReportItem, template.Title, match is null ? "create" : "update", [], [], errors));
                return false;
            }

            var (owner, warnings) = await OwnerAsync(template, match, cancellationToken);

            // Enabling is operational state (someone pauses a report while its recipients are away): a template sets it
            // only on the reports it creates, and an update keeps the server's.
            var input = new ReportInput(
                template.Title,
                template.Kind,
                dashboardId,
                template.Variables?.ToDictionary(v => v.Key, v => (IReadOnlyList<string?>?)v.Value?.ToList()),
                kind == "query" ? template.Query ?? "" : template.Query,
                signalIds,
                template.Format,
                template.Cron,
                template.IntervalMinutes,
                template.TimeZone,
                template.TimeRange,
                template.Recipients,
                channelIds,
                match?.Enabled ?? template.Enabled ?? true);
            return await ApplyAsync<ReportTemplate>(
                ReportItem,
                template.Title,
                match,
                AuditTargets.Report,
                match is null ? AuditActions.ReportCreate : AuditActions.ReportUpdate,
                async () =>
                {
                    Report? before = null, saved;
                    Dictionary<string, string[]>? saveErrors;
                    if (match is null)
                    {
                        (saved, saveErrors, var full) = await service._reports.CreateAsync(input, owner, cancellationToken);
                        if (full)
                        {
                            saveErrors = new() { ["title"] = [$"There can be at most {service._reportOptions.Value.MaxReports.ToString(CultureInfo.InvariantCulture)} reports on this server."] };
                        }
                        else if (saved is not null)
                        {
                            existing.Add(saved);
                        }
                    }
                    else
                    {
                        (before, saved, saveErrors, var conflict) = await service._reports.UpdateAsync(match.Id, input, owner, cancellationToken);
                        if (conflict)
                        {
                            saveErrors = new() { ["title"] = ["The report was saved meanwhile; import again."] };
                        }

                        saveErrors ??= Gone(saved);
                    }

                    // The report as saved, with its dashboard's, signals' and channels' names.
                    var after = saved is null ? null : await service._reports.GetAsync(saved.Id, cancellationToken);

                    // Owners are exported by name: another user of the same name (the first one deleted) is still a change.
                    var unseen = before is not null && after is not null && before.OwnerId != after.OwnerId && before.OwnerName == after.OwnerName
                        ? new[] { new TemplateChange("owner", $"{before.OwnerName ?? "none"} (a user since deleted or renamed)", after.OwnerName) }
                        : null;
                    return new Applied<ReportTemplate>(
                        before is null ? null : ToTemplate(before),
                        after is null ? null : ToTemplate(after),
                        after?.Id,
                        after?.Title,
                        saveErrors is null ? Gone(after) : Rename(saveErrors, ("dashboardId", "dashboard")),
                        warnings,
                        Unseen: unseen);
                },
                cancellationToken);
        }

        /// <summary>
        /// Who a report reads as once imported, and what to say about it. An import through the API: the importer, as a
        /// save makes them (the template's owner, if someone else, is ignored: else an Editor could make a report read as
        /// an Admin). A startup apply: on create, the template's owner if that is an enabled Editor or Admin; on update,
        /// the report's owner (one that has none takes the template's, as on create). Without one while sign-in is on, it
        /// doesn't run (<see cref="NeedsOwner"/>).
        /// </summary>
        private async Task<(ReportOwner Owner, List<string> Warnings)> OwnerAsync(ReportTemplate template, Report? match, CancellationToken cancellationToken)
        {
            var warnings = new List<string>();
            var named = string.IsNullOrWhiteSpace(template.Owner) ? null : template.Owner.Trim();
            if (options.Owner is { } importer)
            {
                if (named is not null && !TemplateDocuments.NameComparer.Equals(named, importer.Name))
                {
                    warnings.Add(importer.Id is null
                        ? $"Its owner in the template ({named}) is ignored: sign-in is off, so it reads as the server."
                        : $"Its owner in the template ({named}) is ignored: an import makes you its owner, as a save does.");
                }

                return (importer, warnings);
            }

            if (match?.OwnerId is not null)
            {
                // Kept, as decided; a template naming someone else, or an owner who can't run it any more, is worth saying.
                if (named is not null && !TemplateDocuments.NameComparer.Equals(named, match.OwnerName))
                {
                    warnings.Add($"Its owner in the template ({named}) is ignored: it reads as {match.OwnerName ?? "its owner"}, and an update keeps its owner.");
                }

                if (service._auth.Value.Enabled && await service.EditorAsync(match.OwnerId, cancellationToken) is null)
                {
                    warnings.Add(
                        $"It reads as {match.OwnerName ?? "its owner"}, who is no longer an enabled Editor or Admin (an update keeps its owner). {NeedsOwner}");
                }

                return (new ReportOwner(match.OwnerId, match.OwnerName), warnings);
            }

            if (named is not null && options.OwnersFromTemplate && await service.EditorNamedAsync(named, cancellationToken) is { } user)
            {
                return (user, warnings);
            }

            if (service._auth.Value.Enabled)
            {
                warnings.Add(named is null || !options.OwnersFromTemplate ? NeedsOwner : $"No enabled Editor or Admin is named “{named}” on this server. {NeedsOwner}");
            }

            return (ReportOwner.Server, warnings);
        }

        /// <summary>
        /// The ids of the named objects (<paramref name="existing"/>: as they are now, in this import's transaction), or
        /// null with the errors (under <paramref name="field"/>) if a name matches none or several.
        /// </summary>
        private static int[]? Resolve(
            IReadOnlyList<string?>? names,
            string field,
            HashSet<string> failed,
            string noun,
            IReadOnlyList<(int Id, string Name)> existing,
            Dictionary<string, string[]> errors)
        {
            var ids = new List<int>();
            var problems = new List<string>();
            foreach (var name in (names ?? []).Select(n => n?.Trim() ?? "").Distinct(TemplateDocuments.NameComparer))
            {
                var found = existing.Where(e => TemplateDocuments.NameComparer.Equals(e.Name.Trim(), name)).Select(e => e.Id).ToList();
                if (name.Length == 0)
                {
                    problems.Add($"Name each {noun} (an empty name).");
                }
                else if (failed.Contains(name))
                {
                    problems.Add($"The {noun} “{name}” in this template can't be imported (see its errors).");
                }
                else if (found.Count == 0)
                {
                    problems.Add($"No {noun} named “{name}”, on this server or in the template.");
                }
                else if (found.Count > 1)
                {
                    problems.Add($"Several {noun}s on this server are named “{name}”: rename all but one.");
                }
                else
                {
                    ids.Add(found[0]);
                }
            }

            if (problems.Count > 0)
            {
                errors[field] = [.. problems];
                return null;
            }

            return [.. ids];
        }

        private static Dictionary<string, string[]>? Gone<T>(T? saved) =>
            saved is null ? new() { ["title"] = ["It was deleted meanwhile; import again."] } : null;

        private static Dictionary<string, string[]> Rename(IReadOnlyDictionary<string, string[]> errors, params (string From, string To)[] names) =>
            errors.ToDictionary(e => names.FirstOrDefault(n => n.From == e.Key).To ?? e.Key, e => e.Value);

        private bool Fail(string kind, string name, object? match, string field, string message)
        {
            Items.Add(new TemplateItem(kind, name, match is null ? "create" : "update", [], [], new Dictionary<string, string[]> { [field] = [message] }));
            return false;
        }

        /// <summary>
        /// Applies one object inside a savepoint, then compares it as it was with as it is saved: no difference (the
        /// template only spells something differently) rolls it back as unchanged; errors roll it back too. A create-only
        /// import skips one that exists.
        /// </summary>
        private async Task<bool> ApplyAsync<T>(
            string kind,
            string name,
            object? match,
            string auditTarget,
            string auditAction,
            Func<Task<Applied<T>>> apply,
            CancellationToken cancellationToken)
            where T : class
        {
            if (match is not null && options.CreateOnly)
            {
                Items.Add(new TemplateItem(kind, name, "skip", [], ["Exists: a create-only import leaves it as it is."], new Dictionary<string, string[]>()));
                return true;
            }

            var savepoint = $"template_{(++_savepoint).ToString(CultureInfo.InvariantCulture)}";
            await transaction.CreateSavepointAsync(savepoint, cancellationToken);
            var (before, after, id, savedName, errors, warnings, auditNote, unseen) = await apply();
            warnings ??= [];
            if (errors is { Count: > 0 } || after is null)
            {
                await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
                _db.ChangeTracker.Clear();
                Items.Add(new TemplateItem(kind, name, match is null ? "create" : "update", [], [], errors ?? new Dictionary<string, string[]>()));
                return false;
            }

            var changes = Diff(before, after) is var diff && unseen is { Count: > 0 }
                ? [.. diff, .. unseen.Where(u => diff.All(c => c.Field != u.Field))]
                : diff;
            if (match is not null && changes.Count == 0)
            {
                await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
                _db.ChangeTracker.Clear();
                Items.Add(new TemplateItem(kind, name, "unchanged", [], warnings, new Dictionary<string, string[]>()));
                return true;
            }

            await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);
            if (!options.DryRun)
            {
                var fields = changes.Select(c => c.Field.Split('.', '[')[0]).Distinct().ToList();
                await service._audit.RecordAsync(
                    auditAction,
                    new AuditTarget(auditTarget, id?.ToString(CultureInfo.InvariantCulture), savedName),
                    (match is null ? "Imported from a template" : $"Imported from a template; changed {string.Join(", ", fields)}")
                        + (auditNote is null ? "" : $". {auditNote}"),
                    actor: options.Actor,
                    cancellationToken: cancellationToken);
            }

            _db.ChangeTracker.Clear();
            Items.Add(new TemplateItem(kind, name, match is null ? "create" : "update", changes, warnings, new Dictionary<string, string[]>()));
            return true;
        }
    }

    /// <summary>The enabled user named <paramref name="name"/> (ignoring case) who is an Editor or Admin, or null.</summary>
    private Task<ReportOwner?> EditorNamedAsync(string name, CancellationToken cancellationToken)
    {
        var normalized = _normalizer.NormalizeName(name);
        return EditorWhereAsync(u => u.NormalizedUserName == normalized, cancellationToken);
    }

    /// <summary>The user <paramref name="id"/> if they are enabled and an Editor or Admin (so a report of theirs runs), or null.</summary>
    private Task<ReportOwner?> EditorAsync(string id, CancellationToken cancellationToken) => EditorWhereAsync(u => u.Id == id, cancellationToken);

    private async Task<ReportOwner?> EditorWhereAsync(System.Linq.Expressions.Expression<Func<TellTailUser, bool>> which, CancellationToken cancellationToken)
    {
        var editors = Role.AtLeast(Role.Editor).Select(Role.Id).ToArray();
        var user = await _db.Users.AsNoTracking().Where(which)
            .Where(u => !u.Disabled && _db.UserRoles.Any(r => r.UserId == u.Id && editors.Contains(r.RoleId)))
            .Select(u => new { u.Id, u.UserName })
            .FirstOrDefaultAsync(cancellationToken);
        return user is null ? null : new ReportOwner(user.Id, user.UserName);
    }

    /// <summary>
    /// One object as an import applied it: as it was (null: created) and as saved (null: not saved), or the errors;
    /// <c>Warnings</c> for the plan, <c>AuditNote</c> appended to its audit entry, <c>Unseen</c> changes the templates
    /// can't show (they are the same, the objects differ).
    /// </summary>
    private sealed record Applied<T>(
        T? Before,
        T? After,
        int? Id,
        string? SavedName,
        IReadOnlyDictionary<string, string[]>? Errors,
        IReadOnlyList<string>? Warnings = null,
        string? AuditNote = null,
        IReadOnlyList<TemplateChange>? Unseen = null)
        where T : class;
}
