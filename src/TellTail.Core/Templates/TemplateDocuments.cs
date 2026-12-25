using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TellTail.Core.Templates;

/// <summary>
/// Reads and writes template documents. A bundle: <c>{"kind": "Bundle", "version": 1, "signals": [...], "dashboards": [...],
/// "channels": [...], "alerts": [...], "rollups": [...], "reports": [...]}</c>. One object: <c>{"kind": "Signal", "version": 1,
/// "spec": {...}}</c> (kinds <c>Signal</c>, <c>Dashboard</c>, <c>Channel</c>, <c>AlertRule</c>, <c>Rollup</c>, <c>Report</c>).
/// Either may carry a <c>$schema</c>, which is ignored. Reading is strict, as the published schema: unknown properties,
/// wrong types and missing required properties are errors. Writing is stable: fixed property order, objects sorted by
/// name, <c>\n</c> line ends, nulls left out.
/// </summary>
public static class TemplateDocuments
{
    /// <summary>The largest document read (a file, or an import request).</summary>
    public const int MaxDocumentBytes = 10 * 1024 * 1024;

    /// <summary>Most objects one import may hold.</summary>
    public const int MaxObjects = 5000;

    /// <summary>The directory layout's folder for each kind.</summary>
    public const string SignalsFolder = "signals";
    public const string DashboardsFolder = "dashboards";
    public const string ChannelsFolder = "channels";
    public const string AlertsFolder = "alerts";
    public const string RollupsFolder = "rollups";
    public const string ReportsFolder = "reports";

    public static IReadOnlyList<string> Folders { get; } = [SignalsFolder, DashboardsFolder, ChannelsFolder, AlertsFolder, RollupsFolder, ReportsFolder];

    /// <summary>Names compare ignoring case (ordinal), as objects are matched.</summary>
    public static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;

    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,

        // Readable TQL (quotes, <, >) in files people edit; never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// The document(s) in <paramref name="json"/>: one document, or (an import request) a JSON array of them, merged
    /// into one bundle. Errors go in <paramref name="errors"/> (with <paramref name="source"/>); null if there were any.
    /// </summary>
    public static TemplateBundle? Parse(string json, string source, List<TemplateError> errors)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: DocumentOptions);
        }
        catch (JsonException ex)
        {
            errors.Add(new TemplateError(source, ex.Path, $"Not valid JSON: {Clean(ex.Message)}"));
            return null;
        }

        var count = errors.Count;
        var parts = new List<TemplateBundle>();
        if (root is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (Read(array[i], $"{source} [{i.ToString(CultureInfo.InvariantCulture)}]", errors) is { } part)
                {
                    parts.Add(part);
                }
            }
        }
        else if (Read(root, source, errors) is { } part)
        {
            parts.Add(part);
        }

        return errors.Count > count ? null : Merge(parts);
    }

    /// <summary>
    /// Every <c>*.json</c> file under <paramref name="directory"/> (any depth, in path order), merged into one bundle:
    /// the directory layout <see cref="ToFiles"/> writes, bundles, or both. Files and folders whose name starts with
    /// <c>.</c> are skipped (<c>.git</c>, and the <c>..data</c> and timestamped copies a mounted ConfigMap holds besides
    /// its links), so each object is read once. Errors (also an unreadable or missing
    /// directory) go in <paramref name="errors"/>; null if there were any.
    /// </summary>
    public static TemplateBundle? ReadDirectory(string directory, List<TemplateError> errors)
    {
        string[] files;
        try
        {
            files = [.. Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(directory, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.StartsWith('.')))
                .Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            errors.Add(new TemplateError(directory, null, $"Can't read the directory: {ex.Message}"));
            return null;
        }

        var count = errors.Count;
        var parts = new List<TemplateBundle>();
        foreach (var file in files)
        {
            var name = Path.GetRelativePath(directory, file).Replace('\\', '/');
            try
            {
                if (new FileInfo(file).Length > MaxDocumentBytes)
                {
                    errors.Add(new TemplateError(name, null, $"Larger than {MaxDocumentBytes / (1024 * 1024)} MB."));
                    continue;
                }

                if (Parse(File.ReadAllText(file), name, errors) is { } part)
                {
                    parts.Add(part);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(new TemplateError(name, null, $"Can't read the file: {ex.Message}"));
            }
        }

        return errors.Count > count ? null : Merge(parts);
    }

    /// <summary>The objects of all <paramref name="parts"/> in one bundle, in order (duplicates are kept: the import reports them).</summary>
    public static TemplateBundle Merge(IEnumerable<TemplateBundle> parts)
    {
        var list = parts.ToList();
        return new TemplateBundle(
            [.. list.SelectMany(p => p.Signals ?? [])],
            [.. list.SelectMany(p => p.Dashboards ?? [])],
            [.. list.SelectMany(p => p.Channels ?? [])],
            [.. list.SelectMany(p => p.Alerts ?? [])],
            [.. list.SelectMany(p => p.Rollups ?? [])],
            [.. list.SelectMany(p => p.Reports ?? [])]);
    }

    /// <summary>The bundle as a document (objects sorted by name, references sorted; the kinds that are null left out).</summary>
    public static string Serialize(TemplateBundle bundle)
    {
        var sorted = Sorted(bundle);
        var node = new JsonObject { ["kind"] = TemplateFormat.Bundle, ["version"] = TemplateFormat.Version };
        foreach (var (name, value) in JsonSerializer.SerializeToNode(sorted, Options)!.AsObject().ToList())
        {
            node[name] = value?.DeepClone();
        }

        return Write(node);
    }

    /// <summary>
    /// The directory layout: one document per object, <c>signals/</c>, <c>dashboards/</c>, <c>channels/</c>,
    /// <c>alerts/</c>, <c>rollups/</c> and <c>reports/</c>, each file named after its object (lower case, <c>-</c> for anything but
    /// letters and digits; a number added where two names would share a file).
    /// </summary>
    public static IReadOnlyList<(string Path, string Json)> ToFiles(TemplateBundle bundle)
    {
        var sorted = Sorted(bundle);
        var files = new List<(string, string)>();
        Add(SignalsFolder, TemplateFormat.Signal, sorted.Signals, s => s.Title);
        Add(DashboardsFolder, TemplateFormat.Dashboard, sorted.Dashboards, d => d.Title);
        Add(ChannelsFolder, TemplateFormat.Channel, sorted.Channels, c => c.Name);
        Add(AlertsFolder, TemplateFormat.AlertRule, sorted.Alerts, a => a.Title);
        Add(RollupsFolder, TemplateFormat.Rollup, sorted.Rollups, r => r.Name);
        Add(ReportsFolder, TemplateFormat.Report, sorted.Reports, r => r.Title);
        return files;

        void Add<T>(string folder, string kind, IReadOnlyList<T>? items, Func<T, string> name)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items ?? [])
            {
                var slug = Slug(name(item));
                var file = slug;
                for (var n = 2; !used.Add(file); n++)
                {
                    file = $"{slug}-{n.ToString(CultureInfo.InvariantCulture)}";
                }

                files.Add(($"{folder}/{file}.json", Single(kind, item)));
            }
        }
    }

    /// <summary>One object as a document of <paramref name="kind"/>.</summary>
    public static string Single<T>(string kind, T spec) => Write(new JsonObject
    {
        ["kind"] = kind,
        ["version"] = TemplateFormat.Version,
        ["spec"] = JsonSerializer.SerializeToNode(spec, Options),
    });

    /// <summary>A file name for <paramref name="name"/>: lower case letters and digits, <c>-</c> between words.</summary>
    public static string Slug(string name)
    {
        var builder = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormKD))
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > 80)
        {
            slug = slug[..80].TrimEnd('-');
        }

        return slug.Length == 0 ? "unnamed" : slug;
    }

    /// <summary>Objects sorted by name (ignoring case, then exactly), references by name; panels keep their order.</summary>
    public static TemplateBundle Sorted(TemplateBundle bundle) => new(
        bundle.Signals is null ? null : [.. bundle.Signals.OrderBy(s => s.Title, NameComparer).ThenBy(s => s.Title, StringComparer.Ordinal)],
        bundle.Dashboards is null ? null : [.. bundle.Dashboards.OrderBy(d => d.Title, NameComparer).ThenBy(d => d.Title, StringComparer.Ordinal)],
        bundle.Channels is null ? null : [.. bundle.Channels.OrderBy(c => c.Name, NameComparer).ThenBy(c => c.Name, StringComparer.Ordinal)],
        bundle.Alerts is null ? null : [.. bundle.Alerts
            .Select(a => a with { Signals = SortNames(a.Signals), Channels = SortNames(a.Channels) })
            .OrderBy(a => a.Title, NameComparer).ThenBy(a => a.Title, StringComparer.Ordinal)],
        bundle.Rollups is null ? null : [.. bundle.Rollups.OrderBy(r => r.Name, NameComparer).ThenBy(r => r.Name, StringComparer.Ordinal)],
        bundle.Reports is null ? null : [.. bundle.Reports
            .Select(r => r with { Signals = SortNames(r.Signals), Channels = SortNames(r.Channels), Variables = SortVariables(r.Variables) })
            .OrderBy(r => r.Title, NameComparer).ThenBy(r => r.Title, StringComparer.Ordinal)]);

    /// <summary>A report's variables by name (ignoring case, then exactly); each one's values keep their order.</summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? SortVariables(IReadOnlyDictionary<string, IReadOnlyList<string>>? variables)
    {
        if (variables is null)
        {
            return null;
        }

        var sorted = new SortedDictionary<string, IReadOnlyList<string>>(
            Comparer<string>.Create((a, b) => NameComparer.Compare(a, b) is var order and not 0 ? order : StringComparer.Ordinal.Compare(a, b)));
        foreach (var (name, values) in variables)
        {
            sorted[name] = values;
        }

        return sorted;
    }

    private static IReadOnlyList<string>? SortNames(IReadOnlyList<string>? names) =>
        names is null ? null : [.. names.Order(NameComparer).ThenBy(n => n, StringComparer.Ordinal)];

    private static string Write(JsonNode node) => node.ToJsonString(Options) + "\n";

    private static TemplateBundle? Read(JsonNode? node, string source, List<TemplateError> errors)
    {
        if (node is not JsonObject document)
        {
            errors.Add(new TemplateError(source, "$", "A template document is a JSON object with \"kind\" and \"version\"."));
            return null;
        }

        var kind = document["kind"] is JsonValue k && k.TryGetValue<string>(out var text) ? text : null;
        if (kind is null)
        {
            errors.Add(new TemplateError(source, "$.kind", "Say what the document holds: \"kind\" is Bundle, Signal, Dashboard, Channel, AlertRule, Rollup or Report."));
            return null;
        }

        if (document["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != TemplateFormat.Version)
        {
            errors.Add(new TemplateError(
                source, "$.version", $"Unsupported template version {document["version"]?.ToJsonString() ?? "(missing)"}: this server reads version {TemplateFormat.Version}."));
            return null;
        }

        var body = new JsonObject();
        foreach (var (name, value) in document.ToList())
        {
            if (name is not ("kind" or "version" or "$schema"))
            {
                body[name] = value?.DeepClone();
            }
        }

        try
        {
            return kind switch
            {
                TemplateFormat.Bundle => ReadBundle(body),
                TemplateFormat.Signal => new TemplateBundle(Signals: [Spec<SignalTemplate>(body)]),
                TemplateFormat.Dashboard => new TemplateBundle(Dashboards: [Spec<DashboardTemplate>(body)]),
                TemplateFormat.Channel => new TemplateBundle(Channels: [Spec<ChannelTemplate>(body)]),
                TemplateFormat.AlertRule => new TemplateBundle(Alerts: [Spec<AlertRuleTemplate>(body)]),
                TemplateFormat.Rollup => new TemplateBundle(Rollups: [Spec<RollupTemplate>(body)]),
                TemplateFormat.Report => new TemplateBundle(Reports: [Spec<ReportTemplate>(body)]),
                _ => throw new TemplateFormatException("$.kind", $"Unknown kind \"{kind}\": use Bundle, Signal, Dashboard, Channel, AlertRule, Rollup or Report."),
            };
        }
        catch (TemplateFormatException ex)
        {
            errors.Add(new TemplateError(source, ex.Path, ex.Message));
        }
        catch (JsonException ex)
        {
            errors.Add(new TemplateError(source, ex.Path, Clean(ex.Message)));
        }

        return null;
    }

    private static TemplateBundle ReadBundle(JsonObject body)
    {
        var bundle = body.Deserialize<TemplateBundle>(Options) ?? TemplateBundle.Empty;
        foreach (var (name, list) in new (string, System.Collections.IEnumerable?)[]
        {
            ("signals", bundle.Signals), ("dashboards", bundle.Dashboards), ("channels", bundle.Channels), ("alerts", bundle.Alerts),
            ("rollups", bundle.Rollups),
            ("reports", bundle.Reports),
        })
        {
            var index = 0;
            foreach (var item in list ?? Array.Empty<object>())
            {
                if (item is null)
                {
                    throw new TemplateFormatException($"$.{name}[{index.ToString(CultureInfo.InvariantCulture)}]", "Expected an object, not null.");
                }

                index++;
            }
        }

        return bundle;
    }

    private static T Spec<T>(JsonObject body)
    {
        foreach (var (name, _) in body)
        {
            if (name != "spec")
            {
                throw new TemplateFormatException($"$.{name}", $"Unknown property \"{name}\": a single-object document holds kind, version and spec.");
            }
        }

        if (body["spec"] is not JsonObject spec)
        {
            throw new TemplateFormatException("$.spec", "Expected \"spec\": the object, as a JSON object.");
        }

        try
        {
            return spec.Deserialize<T>(Options)!;
        }
        catch (JsonException ex)
        {
            throw new JsonException(ex.Message, ex.Path is { } path ? "$.spec" + path.TrimStart('$') : "$.spec", ex.LineNumber, ex.BytePositionInLine, ex);
        }
    }

    /// <summary>The serializer's message without its <c>Path: …</c> tail (the path is reported apart) and .NET type names.</summary>
    private static string Clean(string message)
    {
        var at = message.IndexOf(" Path: ", StringComparison.Ordinal);
        var text = at >= 0 ? message[..at] : message;
        foreach (var (type, name) in TypeNames)
        {
            text = text.Replace(type, name, StringComparison.Ordinal);
        }

        return text;
    }

    private static readonly (string Type, string Name)[] TypeNames =
    [
        ($"{typeof(SignalTemplate).FullName}", "signal"),
        ($"{typeof(DashboardTemplate).FullName}", "dashboard"),
        ($"{typeof(PanelTemplate).FullName}", "panel"),
        ($"{typeof(PanelOptionsTemplate).FullName}", "panel options"),
        ($"{typeof(ThresholdTemplate).FullName}", "threshold"),
        ($"{typeof(ChannelTemplate).FullName}", "channel"),
        ($"{typeof(AlertRuleTemplate).FullName}", "alert rule"),
        ($"{typeof(RollupTemplate).FullName}", "rollup"),
        ($"{typeof(ReportTemplate).FullName}", "report"),
        ($"{typeof(TemplateBundle).FullName}", "bundle"),
        (nameof(SignalTemplate), "signal"),
        (nameof(DashboardTemplate), "dashboard"),
        (nameof(PanelTemplate), "panel"),
        (nameof(PanelOptionsTemplate), "panel options"),
        (nameof(ThresholdTemplate), "threshold"),
        (nameof(ChannelTemplate), "channel"),
        (nameof(AlertRuleTemplate), "alert rule"),
        (nameof(RollupTemplate), "rollup"),
        (nameof(ReportTemplate), "report"),
        (nameof(TemplateBundle), "bundle"),
    ];

    private sealed class TemplateFormatException(string path, string message) : Exception(message)
    {
        public string Path { get; } = path;
    }
}
