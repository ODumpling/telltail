using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.Reports;

/// <summary>A panel's result and how its query reads, as the renderer takes them.</summary>
/// <param name="Ordered">The query orders its rows (<c>order by</c>, a piped <c>sort</c>): categories and series keep its order.</param>
/// <param name="Partial">
/// The query may drop groups (<c>having</c>, <c>limit</c>, a piped <c>limit</c> or <c>where</c> after <c>stats</c>): empty
/// count buckets are gaps rather than 0.
/// </param>
public sealed record PanelResult(AggregateResult Result, DateTimeOffset? From, DateTimeOffset? To, bool Ordered, bool Partial);

/// <summary>A chart's line: label, value per bucket (null: a gap), the index of the column it plots.</summary>
public sealed record ChartSeries(string Label, double?[] Values, int Aggregate);

/// <summary>Chart data: bucket starts and one value per bucket per series; <see cref="Hidden"/> series didn't fit.</summary>
public sealed record TimeSeriesData(DateTimeOffset[] Times, IReadOnlyList<ChartSeries> Series, int Hidden);

/// <summary>A bar or slice.</summary>
public sealed record Category(string Label, double Value, bool Other = false);

/// <summary>Categories of a result: the largest ones, the rest as "Other" if adding them up means something.</summary>
public sealed record CategoryData(IReadOnlyList<Category> Items, string Aggregate, int Hidden);

/// <summary>Time × bucket values: <see cref="Cells"/>[bucket][time], null where no group matched.</summary>
public sealed record HeatmapData(DateTimeOffset[] Times, IReadOnlyList<string> Buckets, IReadOnlyList<bool> WholeBuckets, double?[][] Cells, double Max, string Aggregate, string Bucket);

/// <summary>
/// The shapes dashboard panels draw, worked out from an aggregate result exactly as the web app does
/// (<c>web/src/lib/time-series.ts</c>, <c>web/src/lib/panels.ts</c>), so a report shows what the dashboard shows: a
/// result that doesn't fit its visualization is a table, with the same note.
/// </summary>
public static partial class PanelData
{
    /// <summary>Series beyond this many (smallest totals first) are left out.</summary>
    public const int MaxSeries = 8;

    /// <summary>Gap-filling stops past this many buckets.</summary>
    public const int MaxPoints = 10_000;

    /// <summary>Cells beyond this many make a heatmap a table.</summary>
    public const int MaxHeatmapCells = 20_000;

    /// <summary>Default number of categories pies and bars show.</summary>
    public const int DefaultPieLimit = 6;

    public const int DefaultBarLimit = 10;

    /// <summary>
    /// A value as text: null is "(none)", strings as they are (an attribute's too, which arrives as JSON), times as ISO
    /// instants, other values as JSON.
    /// </summary>
    public static string FormatValue(object? value) => value switch
    {
        null => "(none)",
        string text => text,
        DateTimeOffset time => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        double number => Number(number),
        JsonElement json => json.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => "(none)",
            JsonValueKind.String => json.GetString() ?? "",
            JsonValueKind.Number => IsInteger(json) ? Integer(json) : Number(json.GetDouble()),

            // Written again: what is stored has its non-ASCII characters escaped.
            _ => WriteJson(new StringBuilder(), json).ToString(),
        },
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    // JSON as JavaScript writes it (JSON.stringify): no spaces, only quotes, backslashes and control characters escaped (the
    // built-in encoders also escape emoji and some spaces), numbers as shown elsewhere.
    private static StringBuilder WriteJson(StringBuilder text, JsonElement json)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                text.Append('{');
                var first = true;
                foreach (var (name, value) in Properties(json))
                {
                    WriteString(first ? text : text.Append(','), name).Append(':');
                    WriteJson(text, value);
                    first = false;
                }

                return text.Append('}');
            case JsonValueKind.Array:
                text.Append('[');
                for (var i = 0; i < json.GetArrayLength(); i++)
                {
                    WriteJson(i == 0 ? text : text.Append(','), json[i]);
                }

                return text.Append(']');
            case JsonValueKind.String:
                return WriteString(text, json.GetString() ?? "");
            case JsonValueKind.Number when !IsInteger(json):
                return double.IsFinite(json.GetDouble()) ? text.Append(Number(json.GetDouble())) : text.Append("null");
            case JsonValueKind.Number:
                return text.Append(Integer(json));
            default:
                return text.Append(json.GetRawText());
        }

        static StringBuilder WriteString(StringBuilder text, string value)
        {
            text.Append('"');
            foreach (var c in value)
            {
                _ = c switch
                {
                    '"' => text.Append("\\\""),
                    '\\' => text.Append("\\\\"),
                    '\b' => text.Append("\\b"),
                    '\f' => text.Append("\\f"),
                    '\n' => text.Append("\\n"),
                    '\r' => text.Append("\\r"),
                    '\t' => text.Append("\\t"),
                    < ' ' => text.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"),
                    _ => text.Append(c),
                };
            }

            return text.Append('"');
        }
    }

    // In the order of a JavaScript object: names that are array indexes first, ascending, the others as written.
    private static IEnumerable<(string Name, JsonElement Value)> Properties(JsonElement json) =>
        json.EnumerateObject().Select(p => (p.Name, p.Value)).OrderBy(p => Index(p.Name) ?? uint.MaxValue);

    private static uint? Index(string name) =>
        uint.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < uint.MaxValue
            && index.ToString(CultureInfo.InvariantCulture) == name ? index : null;

    // With all its digits; JavaScript writes -0 as 0.
    private static string Integer(JsonElement number) => number.GetRawText() is var text && text == "-0" ? "0" : text;

    private static bool IsInteger(JsonElement number) => !number.GetRawText().AsSpan().ContainsAny('.', 'e', 'E');

    /// <summary>A value as a number, an attribute's too (which arrives as JSON); null for anything else.</summary>
    public static double? NumberOf(object? value) => value switch
    {
        double number when double.IsFinite(number) => number,
        JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetDouble(out var number) && double.IsFinite(number) => number,
        _ => null,
    };

    /// <summary>
    /// <see cref="NumberOf"/> for a value that is shown: null for an attribute's integer past 2^53 (an ID), which is shown
    /// with all its digits instead (<see cref="FormatValue"/>), as in the web app.
    /// </summary>
    public static double? ShownNumber(object? value) =>
        NumberOf(value) is { } number && !(value is JsonElement json && IsInteger(json) && Math.Abs(number) > 9007199254740991) ? number : null;

    /// <summary>Whether a value is never shown cut short: a number or time, which then reads as another one.</summary>
    public static bool IsWhole(object? value) => value is double or DateTimeOffset or JsonElement { ValueKind: JsonValueKind.Number };

    /// <summary>
    /// A number as JavaScript writes it, and so the web app: the shortest digits that read back as it, in full up to 21
    /// digits and down to 0.000001, else as <c>1e+21</c>.
    /// </summary>
    public static string Number(double value)
    {
        if (!double.IsFinite(value))
        {
            return double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity";
        }

        if (value == 0)
        {
            return "0";
        }

        // .NET has the same digits, but writes them with an exponent from 1E+15 and 1E-05 on.
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var e = text.IndexOf('E', StringComparison.Ordinal);
        if (e < 0)
        {
            return text;
        }

        var sign = value < 0 ? "-" : "";
        var digits = text[sign.Length..e].Replace(".", "", StringComparison.Ordinal);
        var exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return sign + exponent switch
        {
            >= 0 and < 21 when digits.Length <= exponent + 1 => digits.PadRight(exponent + 1, '0'),
            >= 0 and < 21 => $"{digits[..(exponent + 1)]}.{digits[(exponent + 1)..]}",
            < 0 and >= -6 => $"0.{new string('0', -exponent - 1)}{digits}",
            _ => string.Create(CultureInfo.InvariantCulture, $"{digits[0]}{(digits.Length > 1 ? "." : "")}{digits[1..]}e{(exponent < 0 ? "-" : "+")}{Math.Abs(exponent)}"),
        };
    }

    /// <summary>A number for display: up to 3 decimals, grouped, with the unit after it.</summary>
    public static string FormatNumber(double value, string? unit = null)
    {
        // Formatted from its shortest digits: a double's own custom format keeps only 15, and 1766016000123457 has 16.
        var digits = value.ToString("R", CultureInfo.InvariantCulture);
        var text = !double.IsFinite(value) ? digits
            : Math.Abs(value) < 1e28 ? decimal.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture).ToString("#,##0.###", CultureInfo.InvariantCulture)
            : BigInteger.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture);
        if (text == "-0")
        {
            text = "0";
        }

        return string.IsNullOrEmpty(unit) ? text : $"{text} {unit}";
    }

    /// <summary>What a column holds, as TQL: its key's or aggregate's text, even when <c>as</c> named it otherwise.</summary>
    public static string ColumnText(ResultColumn column) => column.Of ?? column.Name;

    /// <summary>The result's single time column, or -1 (none, or more than one).</summary>
    public static int TimeColumn(AggregateResult result)
    {
        var times = result.Columns.Select((c, i) => (c, i)).Where(x => x.c.Type == ColumnType.Time).Select(x => x.i).ToList();
        return times.Count == 1 ? times[0] : -1;
    }

    /// <summary>Index of the first number aggregate column, or -1.</summary>
    public static int NumberAggregate(AggregateResult result)
    {
        for (var i = 0; i < result.Columns.Count; i++)
        {
            if (result.Columns[i] is { Kind: ColumnKind.Aggregate, Type: ColumnType.Number })
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Whether groups of an aggregate add up to the aggregate over their union: <c>count(…)</c> (not distinct) and <c>sum(…)</c>.</summary>
    public static bool IsAdditive(string aggregate) => AdditivePattern().IsMatch(aggregate);

    [GeneratedRegex(@"^(count\((?!distinct\s)|sum\()", RegexOptions.IgnoreCase)]
    private static partial Regex AdditivePattern();

    private static double? AsNumber(object? value) => value is double d && double.IsFinite(d) ? d : null;

    private static DateTimeOffset? AsTime(object? value) => value switch
    {
        DateTimeOffset time => time,
        string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) => parsed,
        _ => null,
    };

    private static string Key(object? value) => value switch
    {
        null or JsonElement { ValueKind: JsonValueKind.Null } => "null",
        string text => "s:" + text,
        double number => "n:" + Number(number),
        DateTimeOffset time => "t:" + time.UtcTicks.ToString(CultureInfo.InvariantCulture),
        JsonElement { ValueKind: JsonValueKind.String } json => "s:" + json.GetString(),
        JsonElement json => "j:" + FormatValue(json),
        _ => "o:" + value,
    };

    /// <summary>Bucket width from a <c>time(5m)</c> column name; null if it isn't one.</summary>
    public static TimeSpan? BucketWidth(string name)
    {
        var match = BucketPattern().Match(name);
        if (!match.Success)
        {
            return null;
        }

        var count = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return match.Groups[2].Value switch
        {
            "s" => TimeSpan.FromSeconds(count),
            "m" => TimeSpan.FromMinutes(count),
            "h" => TimeSpan.FromHours(count),
            _ => TimeSpan.FromDays(count),
        };
    }

    [GeneratedRegex(@"^time\((\d{1,9})([smhd])\)$")]
    private static partial Regex BucketPattern();

    /// <summary>
    /// One series per combination of the non-time group keys and number aggregate, over every bucket in the range
    /// (empty buckets 0 for counts, else gaps). Null when the result has no single time column or number aggregate, was
    /// truncated, or two rows share a bucket and keys. The largest <see cref="MaxSeries"/> are kept.
    /// </summary>
    public static TimeSeriesData? ToTimeSeries(PanelResult panel)
    {
        var result = panel.Result;
        var timeIndex = TimeColumn(result);
        if (timeIndex < 0 || result.Rows.Count == 0 || result.Truncated)
        {
            return null;
        }

        var groups = Enumerable.Range(0, result.Columns.Count).Where(i => result.Columns[i].Kind == ColumnKind.Group && i != timeIndex).ToArray();
        var aggregates = Enumerable.Range(0, result.Columns.Count)
            .Where(i => result.Columns[i] is { Kind: ColumnKind.Aggregate, Type: ColumnType.Number }).ToArray();
        if (aggregates.Length == 0)
        {
            return null;
        }

        var found = new Dictionary<string, (string Label, int Aggregate, int Order, Dictionary<long, double?> Points)>();
        foreach (var row in result.Rows)
        {
            if (AsTime(row[timeIndex]) is not { } time)
            {
                return null;
            }

            var groupLabel = string.Join(" · ", groups.Select(i => FormatValue(row[i])));
            var groupKey = string.Join("\u0001", groups.Select(i => Key(row[i])));
            foreach (var a in aggregates)
            {
                var name = result.Columns[a].Name;
                var label = groupLabel.Length == 0 ? name : aggregates.Length > 1 ? $"{groupLabel} · {name}" : groupLabel;
                var key = $"{groupKey}|{a.ToString(CultureInfo.InvariantCulture)}";
                if (!found.TryGetValue(key, out var line))
                {
                    line = (label, a, found.Count, []);
                    found[key] = line;
                }

                if (!line.Points.TryAdd(time.UtcTicks, AsNumber(row[a])))
                {
                    return null;
                }
            }
        }

        var times = BucketTimes(result, timeIndex, panel.From, panel.To, found.Values.SelectMany(s => s.Points.Keys));
        var ranked = found.Values
            .Select(s => (s, Total: s.Points.Values.Sum(v => Math.Abs(v ?? 0))))
            .OrderBy(x => panel.Ordered ? 0 : -x.Total).ThenBy(x => x.s.Order)
            .ToList();
        var shown = ranked.Take(MaxSeries).Select(x => x.s).OrderBy(s => s.Order).ToList();
        var series = shown.Select(s =>
        {
            double? empty = !panel.Partial && ColumnText(result.Columns[s.Aggregate]).StartsWith("count(", StringComparison.OrdinalIgnoreCase) ? 0 : null;
            var values = times.Select(t => s.Points.TryGetValue(t.UtcTicks, out var v) ? v : empty).ToArray();
            return new ChartSeries(s.Label, values, s.Aggregate);
        }).ToList();
        return new TimeSeriesData(times, series, ranked.Count - shown.Count);
    }

    /// <summary>Every bucket start from the one holding <paramref name="from"/> to the last before <paramref name="to"/> (or the data's own extent).</summary>
    public static DateTimeOffset[] BucketTimes(AggregateResult result, int timeIndex, DateTimeOffset? from, DateTimeOffset? to, IEnumerable<long> dataTicks)
    {
        var unique = dataTicks.Distinct().Order().ToArray();
        var width = BucketWidth(ColumnText(result.Columns[timeIndex]))?.Ticks;
        if (width is not { } w || w <= 0 || unique.Length == 0)
        {
            return [.. unique.Select(t => new DateTimeOffset(t, TimeSpan.Zero))];
        }

        var first = unique[0];
        var last = unique[^1];
        var start = from is { } f && f.UtcTicks < first ? first - ((first - f.UtcTicks + w - 1) / w * w) : first;
        var end = to is { } e && e.UtcTicks > last ? last + ((e.UtcTicks - 1 - last) / w * w) : last;
        var count = ((end - start) / w) + 1;
        if (count <= MaxPoints)
        {
            return [.. Enumerable.Range(0, (int)count).Select(i => new DateTimeOffset(start + (i * w), TimeSpan.Zero))];
        }

        // Too many to fill: keep the empty buckets next to data, so lines drop to 0 (or break) instead of bridging gaps.
        return [.. unique.SelectMany(t => new[] { t - w, t, t + w }).Where(t => t >= start && t <= end).Distinct().Order()
            .Select(t => new DateTimeOffset(t, TimeSpan.Zero))];
    }

    /// <summary>
    /// One category per group of a result without a time key: its keys as the label and its first number aggregate. Null
    /// without a number aggregate, with a time key, or when truncated or empty. Past <paramref name="limit"/> (largest
    /// first, or in the query's order), counts and sums add up as "Other"; other aggregates are left out.
    /// </summary>
    public static CategoryData? ToCategories(PanelResult panel, int limit)
    {
        var result = panel.Result;
        var aggregate = NumberAggregate(result);
        if (aggregate < 0 || result.Truncated || result.Rows.Count == 0 || result.Columns.Any(c => c.Type == ColumnType.Time))
        {
            return null;
        }

        var groups = Enumerable.Range(0, result.Columns.Count).Where(i => result.Columns[i].Kind == ColumnKind.Group).ToArray();
        var all = result.Rows
            .Select((row, order) => (Label: groups.Length == 0 ? result.Columns[aggregate].Name : string.Join(" · ", groups.Select(i => FormatValue(row[i]))),
                Value: AsNumber(row[aggregate]), Order: order))
            .Where(c => c.Value is not null)
            .Select(c => (c.Label, Value: c.Value!.Value, c.Order))
            .ToList();
        if (!panel.Ordered)
        {
            all = [.. all.OrderByDescending(c => c.Value).ThenBy(c => c.Order)];
        }

        var shown = all.Take(limit).Select(c => new Category(c.Label, c.Value)).ToList();
        var rest = all.Skip(limit).ToList();
        var additive = IsAdditive(ColumnText(result.Columns[aggregate]));
        if (rest.Count > 0 && additive)
        {
            shown.Add(new Category("Other", rest.Sum(c => c.Value), Other: true));
        }

        return new CategoryData(shown, result.Columns[aggregate].Name, additive ? 0 : rest.Count);
    }

    /// <summary>
    /// A result grouped by time and one other key as a heatmap: columns are time buckets, rows the other key's values
    /// (numbers ascending, then text, then none). Null without that shape, with two rows for one cell, or truncated; also
    /// null past <see cref="MaxHeatmapCells"/> (<paramref name="tooLarge"/> then says so).
    /// </summary>
    public static HeatmapData? ToHeatmap(PanelResult panel, out bool tooLarge)
    {
        tooLarge = false;
        var result = panel.Result;
        var timeIndex = TimeColumn(result);
        var groups = Enumerable.Range(0, result.Columns.Count).Where(i => result.Columns[i].Kind == ColumnKind.Group && i != timeIndex).ToArray();
        var aggregate = NumberAggregate(result);
        if (timeIndex < 0 || groups.Length != 1 || aggregate < 0 || result.Truncated || result.Rows.Count == 0)
        {
            return null;
        }

        var keyIndex = groups[0];
        var buckets = new Dictionary<string, (string Label, double? Number, bool Whole)>();
        var values = new Dictionary<string, Dictionary<long, double?>>();
        var dataTicks = new List<long>();
        foreach (var row in result.Rows)
        {
            var raw = row[keyIndex];
            var key = Key(raw);
            buckets.TryAdd(key, (FormatValue(raw), NumberOf(raw), IsWhole(raw)));
            if (AsTime(row[timeIndex]) is not { } time)
            {
                return null;
            }

            if (!values.TryGetValue(key, out var cells))
            {
                cells = [];
                values[key] = cells;
            }

            if (!cells.TryAdd(time.UtcTicks, AsNumber(row[aggregate])))
            {
                return null;
            }

            dataTicks.Add(time.UtcTicks);
        }

        var times = BucketTimes(result, timeIndex, panel.From, panel.To, dataTicks);
        var sorted = buckets.OrderBy(b => b.Value.Number is null ? 1 : 0).ThenBy(b => b.Value.Number ?? 0)
            .ThenBy(b => b.Key == "null" ? 1 : 0).ThenBy(b => b.Value.Label, StringComparer.CurrentCulture)
            .ToList();
        if ((long)times.Length * sorted.Count > MaxHeatmapCells)
        {
            tooLarge = true;
            return null;
        }

        double? empty = !panel.Partial && ColumnText(result.Columns[aggregate]).StartsWith("count(", StringComparison.OrdinalIgnoreCase) ? 0 : null;
        var grid = sorted.Select(b => times.Select(t => values[b.Key].TryGetValue(t.UtcTicks, out var v) ? v : empty).ToArray()).ToArray();
        var max = Math.Max(0, grid.SelectMany(r => r).Max(v => v ?? 0));
        return new HeatmapData(times, [.. sorted.Select(b => b.Value.Label)], [.. sorted.Select(b => b.Value.Whole)], grid, max, result.Columns[aggregate].Name, result.Columns[keyIndex].Name);
    }

    /// <summary>The first number aggregate of the first row, with its column's name; null without a number aggregate.</summary>
    public static (double? Value, string Name)? SingleNumber(AggregateResult result)
    {
        var index = NumberAggregate(result);
        return index < 0 ? null : (result.Rows.Count > 0 ? AsNumber(result.Rows[0][index]) : null, result.Columns[index].Name);
    }

    /// <summary>A gauge's scale: min (default 0) to max (default: a round number above the value and 1.2 × the highest threshold).</summary>
    public static (double Min, double Max) GaugeScale(double? value, double? optionMin, double? optionMax, double? highestThreshold)
    {
        var min = optionMin ?? 0;
        if (optionMax is { } max && max > min)
        {
            return (min, max);
        }

        var top = Math.Max(value ?? 0, (highestThreshold ?? 0) * 1.2);
        return (min, min + NiceCeiling(top - min));
    }

    /// <summary>A round number at or above <paramref name="value"/> (1, 2, 2.5 or 5 × a power of ten).</summary>
    public static double NiceCeiling(double value)
    {
        if (value <= 0 || !double.IsFinite(value))
        {
            return 1;
        }

        var power = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var step in (double[])[1, 2, 2.5, 5, 10])
        {
            if (step * power >= value)
            {
                return step * power;
            }
        }

        return 10 * power;
    }

    /// <summary>Why a panel shows a table instead of its visualization (as the web app words it).</summary>
    public static string FallbackNote(string visualization, PanelResult panel, bool heatmapTooLarge)
    {
        var result = panel.Result;
        var label = visualization switch
        {
            "value" => "single value",
            _ => visualization,
        };
        if (result.Truncated)
        {
            return $"Too many rows to show as a {label}; showing a table.";
        }

        if (result.Rows.Count == 0)
        {
            return "No groups matched.";
        }

        if (NumberAggregate(result) < 0)
        {
            return "No number aggregate to show; showing a table.";
        }

        var timeColumns = result.Columns.Count(c => c.Type == ColumnType.Time);
        var hasTime = timeColumns > 0;
        if (visualization is "chart" or "heatmap" && timeColumns > 1)
        {
            return "More than one time(…) column to place rows by; showing a table.";
        }

        const string shared = "Two rows share a time bucket and keys (the query leaves a key out, or replaces one); showing a table.";
        return visualization switch
        {
            "chart" => hasTime ? shared : "Group by time(…) to chart this; showing a table.",
            "pie" => hasTime ? "A pie groups by a category, not time(…); showing a table." : "Nothing positive to show as a pie; showing a table.",
            "bar" => "Bars group by a category, not time(…); showing a table.",
            "heatmap" when heatmapTooLarge =>
                $"Too many time buckets × values for a heatmap (over {MaxHeatmapCells:N0} cells): use a longer time(…) or wider buckets; showing a table.",
            "heatmap" when hasTime && result.Columns.Count(c => c.Kind == ColumnKind.Group && c.Type != ColumnType.Time) == 1 => shared,
            "heatmap" => hasTime
                ? "Group by time(…) and one other key (a bucket such as Elapsed - Elapsed % 100) for a heatmap; showing a table."
                : "Group by time(…) and one other key for a heatmap; showing a table.",
            "map" => "Maps aren't drawn in reports; showing their places as a table.",
            _ => "",
        };
    }

    // ---- How a query reads (web/src/lib/api.ts: hasOrderBy, dropsGroups), from its text.

    /// <summary>The query without its strings and quoted names.</summary>
    private static string Unquoted(string query) => QuotedPattern().Replace(query, " ");

    [GeneratedRegex("'(?:[^']|'')*'|\"(?:[^\"]|\"\")*\"|`(?:[^`]|``)*`")]
    private static partial Regex QuotedPattern();

    private static bool IsPiped(string query) => StageTexts(query) is { Count: > 0 };

    // The query's stages, each its text after its | (outside strings, quoted names and parentheses: a joined query's are
    // its own).
    private static List<string> StageTexts(string query)
    {
        var text = Unquoted(query);
        var stages = new List<string>();
        var depth = 0;
        var start = -1;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth = Math.Max(0, depth - 1);
                    break;
                case '|' when depth == 0:
                    if (start >= 0)
                    {
                        stages.Add(text[start..i]);
                    }

                    start = i + 1;
                    break;
            }
        }

        if (start >= 0)
        {
            stages.Add(text[start..]);
        }

        return stages;
    }

    private static string? Keyword(string stage) => StagePattern().Match(stage) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    private static List<string?> Stages(string query) => [.. StageTexts(query).Select(Keyword)];

    [GeneratedRegex(@"^\s*([\p{L}_]+)")]
    private static partial Regex StagePattern();

    [GeneratedRegex(@"^\s*join\s+inner(?![\p{L}\p{N}_.])", RegexOptions.IgnoreCase)]
    private static partial Regex InnerJoinPattern();

    /// <summary>
    /// Whether the query has <c>order by</c> (a piped one, a <c>sort</c> stage after its last <c>stats</c>: a sort before a
    /// later <c>stats</c> orders only the rows that one reads).
    /// </summary>
    public static bool HasOrderBy(string query)
    {
        if (IsPiped(query))
        {
            var stages = Stages(query);
            return stages.Skip(stages.LastIndexOf("stats") + 1).Contains("sort");
        }

        return OrderByPattern().IsMatch(Unquoted(query));
    }

    [GeneratedRegex(@"(?<![\p{L}\p{N}_.@`])order\s+by(?![\p{L}\p{N}_.])", RegexOptions.IgnoreCase)]
    private static partial Regex OrderByPattern();

    /// <summary>
    /// Whether the query has <c>having</c> or <c>limit</c> (a piped one, a <c>limit</c> stage, or a <c>where</c> or
    /// <c>join inner</c> after <c>stats</c>), which drop groups.
    /// </summary>
    public static bool DropsGroups(string query)
    {
        if (IsPiped(query))
        {
            var texts = StageTexts(query);
            var stages = texts.Select(Keyword).ToList();
            var stats = stages.IndexOf("stats");
            return stages.Contains("limit")
                || (stats >= 0 && texts.Skip(stats + 1).Any(stage => Keyword(stage) == "where" || InnerJoinPattern().IsMatch(stage)));
        }

        return DropsPattern().IsMatch(Unquoted(query));
    }

    [GeneratedRegex(@"(?<![\p{L}\p{N}_.@`])(?:having(?![\p{L}\p{N}_.@`])(?!\s*(?:(?:and|or|asc|desc|in|like|ci_contains|matches|search|not\s+in)(?![\p{L}\p{N}_.])|[=<>!,)+*/%\[]|$))|limit\s+\d)", RegexOptions.IgnoreCase)]
    private static partial Regex DropsPattern();
}
