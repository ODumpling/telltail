using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;

namespace TellTail.Ingest.Pipelines;

/// <summary>A processor that isn't valid: <see cref="Field"/> is its setting at fault (<c>pattern</c>, <c>field</c>, ...).</summary>
public sealed class PipelineConfigException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>
/// Checks processors and builds their steps (<see cref="ProcessorStep"/>), once per pipeline change: everything that can be
/// worked out ahead (field names, regular expressions, time zones, mappings) is, so running a step is cheap.
/// </summary>
public static class PipelineCompiler
{
    /// <summary>
    /// How long an extraction pattern may run on one value before the run fails (the event is tagged, as for any failure,
    /// and the run counted in <see cref="PipelineCounters.Timeouts"/>); <see cref="PipelineServices.MatchTimeout"/> sets it.
    /// </summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How much of its field an extraction pattern reads: the first 64 KiB (characters); text past it is never matched, so
    /// a pattern anchored at the end (<c>$</c>) matches the end of that part.
    /// </summary>
    public const int MaxExtractInput = 64 * 1024;

    /// <summary>Whether a custom format names a month (<c>M</c>) but no year (<c>y</c>), outside quoted or escaped text.</summary>
    public static bool IsYearLess(string format)
    {
        var letters = DateLetters(format);
        return letters.Contains('M') && !letters.Contains('y');
    }

    /// <summary>Whether a custom format has no date at all (no year <c>y</c>, month <c>M</c> or day <c>d</c>): a time of day, such as <c>HH:mm:ss</c>.</summary>
    public static bool IsTimeOnly(string format)
    {
        var letters = DateLetters(format);
        return !letters.Contains('y') && !letters.Contains('M') && !letters.Contains('d');
    }

    /// <summary>The date letters (<c>y M d</c>) a custom format uses outside quoted or escaped text.</summary>
    private static HashSet<char> DateLetters(string format)
    {
        var letters = new HashSet<char>();
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c is '\'' or '"')
            {
                var end = format.IndexOf(c, i + 1);
                i = end < 0 ? format.Length : end;
            }
            else if (c == '\\')
            {
                i++;
            }
            else if (c is 'y' or 'M' or 'd')
            {
                letters.Add(c);
            }
        }

        return letters;
    }

    /// <summary>Timestamp formats that aren't .NET custom formats.</summary>
    public static IReadOnlyList<string> TimestampKeywords { get; } = ["iso8601", "unix", "unix_ms", "unix_us", "unix_ns"];

    /// <summary>
    /// Builds the processor's step (its condition is compiled by the caller). <paramref name="time"/> is the clock a custom
    /// timestamp format without a year reads the year from (the system clock when null); <paramref name="services"/> are
    /// what enrichment processors look things up in (none when null: they compile, but do nothing).
    /// </summary>
    /// <exception cref="PipelineConfigException">It isn't valid.</exception>
    public static ProcessorStep Compile(PipelineProcessor processor, TimeProvider? time = null, PipelineServices? services = null) => processor switch
    {
        ExtractProcessor p => CompileExtract(p, (services ?? PipelineServices.None).MatchTimeout),
        SplitProcessor p => CompileSplit(p),
        JsonParseProcessor p => new JsonStep(Source(p.Field), p.Target is null ? null : Target(p.Target, "target")),
        KeyValueProcessor p => CompileKeyValue(p),
        RenameProcessor p => CompileRename(p),
        RemoveProcessor p => CompileRemove(p),
        SetProcessor p => CompileSet(p),
        TimestampProcessor p => CompileTimestamp(p, time ?? TimeProvider.System),
        LevelProcessor p => CompileLevel(p),
        GeoIpProcessor p => new GeoIpStep(Source(p.Field), EnrichmentTarget(p.Field, p.Target, GeoIpProcessor.TargetSuffix), services ?? PipelineServices.None),
        UserAgentProcessor p => new UserAgentStep(Source(p.Field), EnrichmentTarget(p.Field, p.Target, UserAgentProcessor.TargetSuffix), services ?? PipelineServices.None),
        LookupProcessor p => CompileLookup(p, services ?? PipelineServices.None),
        UnknownProcessor p => throw new PipelineConfigException(
            "type", $"This server {p.Reason}, so it doesn't run here."),
        _ => throw new PipelineConfigException("type", $"Unknown processor type {processor.Type}."),
    };

    private static ExtractStep CompileExtract(ExtractProcessor p, TimeSpan matchTimeout)
    {
        var field = Source(p.Field);
        if (string.IsNullOrEmpty(p.Pattern) || p.Pattern.Length > Pipeline.MaxPatternLength || p.Pattern.Contains('\0'))
        {
            throw new PipelineConfigException("pattern", $"A pattern of 1–{Pipeline.MaxPatternLength} characters is required.");
        }

        string expanded;
        IReadOnlyDictionary<string, (string Field, bool Number)> named;
        try
        {
            expanded = NamedPatterns.Expand(p.Pattern, out named);
        }
        catch (ArgumentException ex)
        {
            throw new PipelineConfigException("pattern", ex.Message);
        }

        if (expanded.Length > Pipeline.MaxExpandedPatternLength)
        {
            throw new PipelineConfigException(
                "pattern", $"The pattern is too long once its named patterns are expanded (at most {Pipeline.MaxExpandedPatternLength} characters).");
        }

        Regex regex;
        try
        {
            // The linear-time engine: no pattern can take more than time proportional to the text.
            regex = new Regex(expanded, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeout);
        }
        catch (NotSupportedException)
        {
            throw new PipelineConfigException(
                "pattern", "Lookarounds, backreferences, atomic groups and conditionals aren't supported: patterns run in linear time.");
        }
        catch (ArgumentException ex)
        {
            throw new PipelineConfigException("pattern", $"Not a valid regular expression: {(ex as RegexParseException)?.Error.ToString() ?? ex.Message}.");
        }

        List<(string Group, string Field, bool Number)> captures = [];
        foreach (var name in regex.GetGroupNames())
        {
            if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            if (named.TryGetValue(name, out var capture))
            {
                captures.Add((name, Target(capture.Field, "pattern"), capture.Number));
            }
            else
            {
                captures.Add((name, Target(name, "pattern"), false));
            }
        }

        if (captures.Count == 0)
        {
            throw new PipelineConfigException("pattern", "The pattern captures nothing: name a group (?<name>...) or a named pattern's field %{word:name}.");
        }

        return new ExtractStep(field, regex, [.. captures]);
    }

    private static SplitStep CompileSplit(SplitProcessor p)
    {
        var field = Source(p.Field);
        if (string.IsNullOrEmpty(p.Delimiter) || p.Delimiter.Length > Pipeline.MaxNameLength || p.Delimiter.Contains('\0'))
        {
            throw new PipelineConfigException("delimiter", $"A delimiter of 1–{Pipeline.MaxNameLength} characters is required.");
        }

        if (p.Columns is null || p.Columns.Count == 0 || p.Columns.Count > Pipeline.MaxListLength)
        {
            throw new PipelineConfigException("columns", $"Name 1–{Pipeline.MaxListLength} columns.");
        }

        var columns = p.Columns.Select(c => string.IsNullOrWhiteSpace(c) ? "" : Target(c.Trim(), "columns")).ToArray();
        return columns.All(c => c.Length == 0)
            ? throw new PipelineConfigException("columns", "Name at least one column (an empty name skips its part).")
            : new SplitStep(field, p.Delimiter, columns, p.Trim);
    }

    private static KeyValueStep CompileKeyValue(KeyValueProcessor p)
    {
        var field = Source(p.Field);
        var pairs = p.PairSeparator ?? "";
        if (pairs.Length > Pipeline.MaxNameLength || pairs.Contains('\0'))
        {
            throw new PipelineConfigException("pairSeparator", $"The pair separator can be at most {Pipeline.MaxNameLength} characters.");
        }

        if (string.IsNullOrEmpty(p.ValueSeparator) || p.ValueSeparator.Length > Pipeline.MaxNameLength || p.ValueSeparator.Contains('\0'))
        {
            throw new PipelineConfigException("valueSeparator", $"A value separator of 1–{Pipeline.MaxNameLength} characters is required.");
        }

        if (pairs.Length > 0 && (pairs.Contains(p.ValueSeparator, StringComparison.Ordinal) || p.ValueSeparator.Contains(pairs, StringComparison.Ordinal)))
        {
            throw new PipelineConfigException("valueSeparator", "The value separator and the pair separator must differ.");
        }

        var prefix = p.Prefix ?? "";
        if (prefix.Length > Pipeline.MaxNameLength || prefix.Contains('\0') || prefix.StartsWith('@'))
        {
            throw new PipelineConfigException("prefix", $"The prefix can be at most {Pipeline.MaxNameLength} characters and can't start with @.");
        }

        return new KeyValueStep(field, pairs, p.ValueSeparator, prefix);
    }

    private static RenameStep CompileRename(RenameProcessor p)
    {
        var from = Name(p.Field, "field", writes: false);
        if (PipelineFields.BuiltIn(from) is { } builtIn && !PipelineFields.Optional.Contains(builtIn))
        {
            throw new PipelineConfigException("field", $"{builtIn} can't be renamed (it can't be missing); copy it with a set processor.");
        }

        var to = Target(p.To, "to");
        return from == to ? throw new PipelineConfigException("to", "Rename to a different field.") : new RenameStep(from, to);
    }

    private static RemoveStep CompileRemove(RemoveProcessor p)
    {
        if (p.Fields is null || p.Fields.Count == 0 || p.Fields.Count > Pipeline.MaxListLength)
        {
            throw new PipelineConfigException("fields", $"Name 1–{Pipeline.MaxListLength} fields to remove.");
        }

        var fields = new List<string>();
        foreach (var name in p.Fields)
        {
            var field = Name(name, "fields", writes: false);
            if (PipelineFields.BuiltIn(field) is { } builtIn && !PipelineFields.Optional.Contains(builtIn))
            {
                throw new PipelineConfigException("fields", $"{builtIn} can't be removed.");
            }

            fields.Add(field);
        }

        return new RemoveStep([.. fields.Distinct(StringComparer.Ordinal)]);
    }

    private static SetStep CompileSet(SetProcessor p)
    {
        var field = Target(p.Field, "field");
        var builtIn = PipelineFields.BuiltIn(field);
        if (p.CopyFrom is not null)
        {
            if (p.Value is not null)
            {
                throw new PipelineConfigException("value", "Give a value or a field to copy from, not both.");
            }

            var from = Name(p.CopyFrom, "copyFrom", writes: false);
            return from == field ? throw new PipelineConfigException("copyFrom", "Copy from a different field.") : new SetStep(field, null, from);
        }

        if (p.Value is not { } value || value.ValueKind == JsonValueKind.Undefined)
        {
            throw new PipelineConfigException("value", "Give a value, or a field to copy from.");
        }

        if (value.GetRawText().Length > Pipeline.MaxValueLength)
        {
            throw new PipelineConfigException("value", $"The value can be at most {Pipeline.MaxValueLength} characters of JSON.");
        }

        if (builtIn is not null)
        {
            var ok = value.ValueKind switch
            {
                JsonValueKind.String => !value.GetString()!.Contains('\0'),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => true,
                JsonValueKind.Null => PipelineFields.Optional.Contains(builtIn),
                _ => false,
            };
            if (!ok)
            {
                throw new PipelineConfigException("value", $"{builtIn} takes text.");
            }
        }
        else if (EventNormalizer.HasNumberToRewrite(value))
        {
            value = EventNormalizer.RewriteNumbers(value);
        }

        return new SetStep(field, value.Clone(), null);
    }

    private static TimestampStep CompileTimestamp(TimestampProcessor p, TimeProvider time)
    {
        var field = Source(p.Field);
        if (p.Formats is null || p.Formats.Count == 0 || p.Formats.Count > Pipeline.MaxListLength)
        {
            throw new PipelineConfigException("formats", $"Give 1–{Pipeline.MaxListLength} formats.");
        }

        var formats = new List<string>();
        foreach (var format in p.Formats)
        {
            var text = format?.Trim() ?? "";
            if (text.Length == 0 || text.Length > Pipeline.MaxNameLength || text.Contains('\0'))
            {
                throw new PipelineConfigException("formats", $"Each format must be 1–{Pipeline.MaxNameLength} characters.");
            }

            var keyword = TimestampKeywords.FirstOrDefault(k => string.Equals(k, text, StringComparison.OrdinalIgnoreCase));
            if (keyword is null)
            {
                try
                {
                    // A custom format must at least format a time: one that can't is no format.
                    _ = new DateTime(2026, 12, 7, 10, 30, 0, DateTimeKind.Utc).ToString(text, CultureInfo.InvariantCulture);
                }
                catch (FormatException)
                {
                    throw new PipelineConfigException("formats", $"{text} isn't a date and time format.");
                }

                if (text.Length == 1)
                {
                    throw new PipelineConfigException("formats", $"{text}: use a custom format (yyyy-MM-dd HH:mm:ss), not a one-letter standard format.");
                }
            }

            formats.Add(keyword ?? text);
        }

        TimeZoneInfo? zone = null;
        if (!string.IsNullOrWhiteSpace(p.TimeZone))
        {
            if (p.TimeZone.Length > Pipeline.MaxNameLength)
            {
                throw new PipelineConfigException("timeZone", "Unknown time zone.");
            }

            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(p.TimeZone.Trim());
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new PipelineConfigException("timeZone", $"Unknown time zone {p.TimeZone.Trim()}: use an IANA id such as Europe/Oslo.");
            }
        }

        return new TimestampStep(field, [.. formats], zone, time);
    }

    private static LevelStep CompileLevel(LevelProcessor p)
    {
        var field = Source(p.Field);
        var mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (p.Mapping is { Count: > Pipeline.MaxListLength })
        {
            throw new PipelineConfigException("mapping", $"At most {Pipeline.MaxListLength} mapping entries.");
        }

        foreach (var (from, to) in p.Mapping ?? new Dictionary<string, string>())
        {
            var key = from.Trim();
            if (key.Length == 0 || key.Length > Pipeline.MaxNameLength)
            {
                throw new PipelineConfigException("mapping", $"Each value to map must be 1–{Pipeline.MaxNameLength} characters.");
            }

            var level = LogLevels.Normalize(to);
            if (string.IsNullOrWhiteSpace(to) || LogLevels.Rank(level) is null)
            {
                throw new PipelineConfigException("mapping", $"{key} must map to a level: {string.Join(", ", LogLevels.All)}.");
            }

            if (!mapping.TryAdd(key, level))
            {
                throw new PipelineConfigException("mapping", $"{key} is mapped twice.");
            }
        }

        return new LevelStep(field, mapping);
    }

    /// <summary>
    /// The attribute an enrichment processor stores its object in: <paramref name="target"/>, or the source field's name
    /// (without its <c>@</c>) and <paramref name="suffix"/>. Never a built-in: they take text.
    /// </summary>
    public static string EnrichmentTarget(string? field, string? target, string suffix)
    {
        var name = string.IsNullOrWhiteSpace(target) ? (field?.Trim().TrimStart('@') ?? "") + suffix : target;
        var resolved = Target(name, "target");
        return PipelineFields.BuiltIn(resolved) is not null
            ? throw new PipelineConfigException("target", "Store it in an attribute: built-ins such as @Message take text, not an object.")
            : resolved;
    }

    private static LookupStep CompileLookup(LookupProcessor p, PipelineServices services)
    {
        var field = Source(p.Field);
        var table = p.Table?.Trim() ?? "";
        if (!LookupTables.IsValidName(table))
        {
            throw new PipelineConfigException(
                "table", $"Name a lookup table: 1–{LookupTables.MaxNameLength} lower-case letters, digits, _ and -.");
        }

        var keyColumn = p.KeyColumn?.Trim() ?? "";
        if (keyColumn.Length == 0 || keyColumn.Length > Pipeline.MaxNameLength || keyColumn.Contains('\0'))
        {
            throw new PipelineConfigException("keyColumn", $"Name the key column (1–{Pipeline.MaxNameLength} characters).");
        }

        if (p.Columns is { Count: > Pipeline.MaxListLength })
        {
            throw new PipelineConfigException("columns", $"Name at most {Pipeline.MaxListLength} columns.");
        }

        var columns = new List<string>();
        foreach (var column in p.Columns ?? [])
        {
            var name = column?.Trim() ?? "";
            if (name.Length == 0 || name.Length > Pipeline.MaxNameLength || name.Contains('\0'))
            {
                throw new PipelineConfigException("columns", $"Each column name must be 1–{Pipeline.MaxNameLength} characters.");
            }

            columns.Add(name);
        }

        var prefix = p.Prefix ?? "";
        if (prefix.Length > Pipeline.MaxNameLength || prefix.Contains('\0') || prefix.StartsWith('@'))
        {
            throw new PipelineConfigException("prefix", $"The prefix can be at most {Pipeline.MaxNameLength} characters and can't start with @.");
        }

        return new LookupStep(field, table, keyColumn, [.. columns.Distinct(StringComparer.Ordinal)], prefix, p.IgnoreCase, services);
    }

    /// <summary>A field read as text: a built-in or an attribute (canonical spelling).</summary>
    private static string Source(string? name) => Name(name, "field", writes: false);

    /// <summary>A field written to: an attribute, or a built-in other than <c>@Timestamp</c>.</summary>
    private static string Target(string? name, string setting) => Name(name, setting, writes: true);

    private static string Name(string? name, string setting, bool writes)
    {
        var text = name?.Trim() ?? "";
        if (text.Length == 0 || text.Length > Pipeline.MaxNameLength || text.Contains('\0'))
        {
            throw new PipelineConfigException(setting, $"A field name of 1–{Pipeline.MaxNameLength} characters is required.");
        }

        if (!text.StartsWith('@'))
        {
            return text;
        }

        if (string.Equals(text, PipelineFields.Timestamp, StringComparison.OrdinalIgnoreCase))
        {
            throw new PipelineConfigException(setting, writes ? "Set @Timestamp with a timestamp processor." : "@Timestamp can't be read by processors.");
        }

        return PipelineFields.BuiltIn(text)
            ?? throw new PipelineConfigException(setting, $"{text} isn't a built-in: use {string.Join(", ", PipelineFields.BuiltIns)}, or a name without @.");
    }
}

/// <summary>What a step did to an event.</summary>
public enum StepOutcome
{
    /// <summary>Its condition didn't match: it didn't run.</summary>
    Skipped,

    /// <summary>It ran, but the field it reads is missing.</summary>
    NothingToDo,

    /// <summary>It ran and did its work.</summary>
    Applied,

    /// <summary>It ran and failed (the event is tagged, unless the processor ignores failures).</summary>
    Failed,
}

/// <summary>A compiled processor: safe to share across threads.</summary>
public abstract class ProcessorStep
{
    /// <summary>Applies the step; returns why it failed, or null (<paramref name="applied"/> says whether it did anything).</summary>
    public abstract string? Apply(PipelineEvent e, out bool applied);
}

internal sealed class ExtractStep(string field, Regex regex, (string Group, string Field, bool Number)[] captures) : ProcessorStep
{
    /// <summary>The pattern's time limit (<see cref="PipelineServices.MatchTimeout"/>).</summary>
    internal TimeSpan MatchTimeout => regex.MatchTimeout;

    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text))
        {
            return null;
        }

        var match = text.Length > PipelineCompiler.MaxExtractInput ? regex.Match(text, 0, PipelineCompiler.MaxExtractInput) : regex.Match(text);
        if (!match.Success)
        {
            return "the pattern didn't match";
        }

        // Every capture is checked before any is written: a failure leaves the event as it was.
        var values = new (string Field, JsonElement Value)[captures.Length];
        var count = 0;
        foreach (var (group, target, number) in captures)
        {
            var g = match.Groups[group];
            if (g.Success)
            {
                var value = number ? PipelineValues.NumberOrString(g.Value) : PipelineValues.String(g.Value);
                if (PipelineEvent.Check(target, value) is { } error)
                {
                    return error;
                }

                values[count++] = (target, value);
            }
        }

        for (var i = 0; i < count; i++)
        {
            e.Set(values[i].Field, values[i].Value);
        }

        applied = true;
        return null;
    }
}

internal sealed class SplitStep(string field, string delimiter, string[] columns, bool trim) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text))
        {
            return null;
        }

        var parts = text.Split(delimiter, columns.Length);
        if (parts.Length < columns.Length)
        {
            return $"found {parts.Length} parts, expected {columns.Length}";
        }

        // Every part is checked before any is written: a failure leaves the event as it was.
        var values = new JsonElement[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i].Length > 0)
            {
                values[i] = PipelineValues.String(trim ? parts[i].Trim() : parts[i]);
                if (PipelineEvent.Check(columns[i], values[i]) is { } error)
                {
                    return error;
                }
            }
        }

        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i].Length > 0)
            {
                e.Set(columns[i], values[i]);
            }
        }

        applied = true;
        return null;
    }
}

internal sealed class JsonStep(string field, string? target) : ProcessorStep
{
    private static readonly JsonReaderOptions Options = new() { MaxDepth = 64 };

    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text))
        {
            return null;
        }

        var start = text.IndexOf('{');
        if (start < 0)
        {
            return "there is no JSON object";
        }

        JsonElement value;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text, start, text.Length - start), Options);
            value = JsonElement.ParseValue(ref reader);
        }
        catch (JsonException)
        {
            return "not a valid JSON object";
        }

        if (EventNormalizer.HasNumberToRewrite(value))
        {
            value = EventNormalizer.RewriteNumbers(value);
        }

        if (target is not null)
        {
            if (e.Set(target, value) is { } error)
            {
                return error;
            }

            applied = true;
            return null;
        }

        var count = 0;
        foreach (var property in value.EnumerateObject())
        {
            if (++count > Pipeline.MaxAttributesPerRun)
            {
                return $"the object has more than {Pipeline.MaxAttributesPerRun} keys";
            }

            if (property.Name.Length == 0 || property.Name.Contains('\0'))
            {
                return "the object has an empty key or one with NUL characters";
            }
        }

        // Keys are always attributes, even ones that look like built-ins (@m, @Level).
        foreach (var property in value.EnumerateObject())
        {
            e.SetAttribute(property.Name, property.Value);
        }

        applied = true;
        return null;
    }
}

internal sealed class KeyValueStep(string field, string pairSeparator, string valueSeparator, string prefix) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text))
        {
            return null;
        }

        var pairs = Parse(text);
        if (pairs.Count == 0)
        {
            return "there are no key/value pairs";
        }

        foreach (var (key, value) in pairs)
        {
            e.SetAttribute(prefix + key, PipelineValues.String(value));
        }

        applied = true;
        return null;
    }

    internal List<(string Key, string Value)> Parse(string text)
    {
        List<(string, string)> pairs = [];
        var i = 0;
        var n = text.Length;
        while (i < n && pairs.Count < Pipeline.MaxAttributesPerRun)
        {
            // Separators (and white space) between pairs.
            while (i < n && (char.IsWhiteSpace(text[i]) || AtPairSeparator(text, i)))
            {
                i += pairSeparator.Length > 0 && AtPairSeparator(text, i) ? pairSeparator.Length : 1;
            }

            var keyStart = i;
            while (i < n && !At(text, i, valueSeparator) && !AtPairSeparator(text, i))
            {
                i++;
            }

            if (i >= n || !At(text, i, valueSeparator))
            {
                // A word without a value separator: not a pair.
                continue;
            }

            var key = text[keyStart..i].Trim();
            i += valueSeparator.Length;
            string value;
            if (i < n && text[i] == '"')
            {
                value = Quoted(text, ref i);
                while (i < n && !AtPairSeparator(text, i))
                {
                    i++;
                }
            }
            else
            {
                var valueStart = i;
                while (i < n && !AtPairSeparator(text, i))
                {
                    i++;
                }

                value = pairSeparator.Length == 0 ? text[valueStart..i] : text[valueStart..i].Trim();
            }

            if (key.Length > 0)
            {
                pairs.Add((key, value));
            }
        }

        return pairs;
    }

    private bool AtPairSeparator(string text, int i) =>
        pairSeparator.Length == 0 ? char.IsWhiteSpace(text[i]) : At(text, i, pairSeparator);

    private static bool At(string text, int i, string what) => string.CompareOrdinal(text, i, what, 0, what.Length) == 0;

    /// <summary>A double-quoted value from <paramref name="i"/> (its opening quote): <c>\"</c> and <c>\\</c> unescape.</summary>
    private static string Quoted(string text, ref int i)
    {
        var value = new StringBuilder();
        i++;
        while (i < text.Length)
        {
            var c = text[i++];
            if (c == '"')
            {
                break;
            }

            if (c == '\\' && i < text.Length && text[i] is '"' or '\\')
            {
                c = text[i++];
            }

            value.Append(c);
        }

        return value.ToString();
    }
}

internal sealed class RenameStep(string from, string to) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetValue(from, out var value))
        {
            return null;
        }

        if (e.Set(to, value) is { } error)
        {
            return error;
        }

        e.Remove(from);
        applied = true;
        return null;
    }
}

internal sealed class RemoveStep(string[] fields) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        foreach (var field in fields)
        {
            applied |= e.Remove(field);
        }

        return null;
    }
}

internal sealed class SetStep(string field, JsonElement? value, string? copyFrom) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        JsonElement v;
        if (copyFrom is null)
        {
            v = value!.Value;
        }
        else if (!e.TryGetValue(copyFrom, out v))
        {
            return null;
        }

        if (e.Set(field, v) is { } error)
        {
            return error;
        }

        applied = true;
        return null;
    }
}

internal sealed class TimestampStep(string field, string[] formats, TimeZoneInfo? zone, TimeProvider time) : ProcessorStep
{
    private const DateTimeStyles Styles = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.RoundtripKind;

    /// <summary>Custom formats with a month but no year: read in the current year, or the one before or after (see <see cref="YearLess"/>).</summary>
    private readonly HashSet<string> _yearLess = [.. formats.Where(f => !PipelineCompiler.TimestampKeywords.Contains(f) && PipelineCompiler.IsYearLess(f))];

    /// <summary>Custom formats with no date: read on today's date, or the day before or after (see <see cref="TimeOnly"/>).</summary>
    private readonly HashSet<string> _timeOnly = [.. formats.Where(f => !PipelineCompiler.TimestampKeywords.Contains(f) && PipelineCompiler.IsTimeOnly(f))];

    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text))
        {
            return null;
        }

        text = text.Trim();
        var outOfRange = false;
        foreach (var format in formats)
        {
            if (TryParse(text, format) is { } at)
            {
                if (at >= DateTimeOffset.UnixEpoch && at <= EventNormalizer.MaxTimestamp)
                {
                    e.SetTimestamp(at);
                    applied = true;
                    return null;
                }

                outOfRange = true;
            }
        }

        return outOfRange ? "the time is before 1970 or after 2149-06-06" : "no format matched the time";
    }

    internal DateTimeOffset? TryParse(string text, string format)
    {
        switch (format)
        {
            case "unix":
                return Unix(text, TimeSpan.TicksPerSecond);
            case "unix_ms":
                return Unix(text, TimeSpan.TicksPerMillisecond);
            case "unix_us":
                return Unix(text, TimeSpan.TicksPerMicrosecond);
            case "unix_ns":
                return Unix(text, 0.01m);
            case "iso8601":
                return EventNormalizer.TryParseIsoDateTime(text, out _) ? Local(text, null) : null;
            default:
                return _yearLess.Contains(format) ? YearLess(text, format)
                    : _timeOnly.Contains(format) ? TimeOnly(text, format)
                    : Local(text, format);
        }
    }

    /// <summary>
    /// A time whose format has no year (<c>MMM dd HH:mm:ss</c>, as syslog writes): read in the current year of <c>time</c>
    /// (in <see cref="zone"/>); in the year before when that puts it more than a day ahead of now (December's lines read in
    /// January), or the year after when that puts it more than 300 days ago and the next year's isn't more than a day ahead
    /// (January's lines read on December 31st, from a clock a little ahead).
    /// </summary>
    private DateTimeOffset? YearLess(string text, string format)
    {
        var now = time.GetUtcNow();
        var year = (zone is null ? now : TimeZoneInfo.ConvertTime(now, zone)).Year;
        var withYear = format + "'|'yyyy";
        DateTimeOffset? In(int y) => Local(text + "|" + y.ToString("D4", CultureInfo.InvariantCulture), withYear);

        var at = In(year);
        if (at is null || at > now.AddDays(1))
        {
            // Also a February 29th that the current year doesn't have.
            at = In(year - 1) ?? at;
        }
        else if (at < now.AddDays(-300) && In(year + 1) is { } next && next <= now.AddDays(1))
        {
            at = next;
        }

        return at;
    }

    /// <summary>
    /// A time whose format has no date (<c>HH:mm:ss</c>): read on today's date in <see cref="zone"/> (from <c>time</c>, not
    /// the system clock), or on the day before or after when that is nearer now (a line from just before midnight read
    /// just after it).
    /// </summary>
    private DateTimeOffset? TimeOnly(string text, string format)
    {
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime((zone is null ? now : TimeZoneInfo.ConvertTime(now, zone)).DateTime);
        var withDate = format + "'|'yyyy'-'MM'-'dd";
        DateTimeOffset? On(DateOnly day) => Local(text + "|" + day.ToString("yyyy'-'MM'-'dd", CultureInfo.InvariantCulture), withDate);

        var at = On(today);
        if (at > now.AddHours(12))
        {
            at = On(today.AddDays(-1)) ?? at;
        }
        else if (at < now.AddHours(-12))
        {
            at = On(today.AddDays(1)) ?? at;
        }

        return at;
    }

    private static DateTimeOffset? Unix(string text, decimal ticksPerUnit)
    {
        if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var units))
        {
            return null;
        }

        // Past the latest time an event can have (or before 1970): out of range, checked before multiplying (which could
        // overflow).
        return units < 0 || units > (EventNormalizer.MaxTimestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / ticksPerUnit
            ? DateTimeOffset.MinValue
            : DateTimeOffset.UnixEpoch.AddTicks((long)decimal.Round(units * ticksPerUnit));
    }

    /// <summary>The time, in <see cref="zone"/> (UTC when null) when it has no offset of its own.</summary>
    private DateTimeOffset? Local(string text, string? format)
    {
        var parsed = format is null
            ? DateTime.TryParse(text, CultureInfo.InvariantCulture, Styles, out var at)
            : DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, Styles, out at);
        if (!parsed)
        {
            return null;
        }

        if (at.Kind != DateTimeKind.Unspecified)
        {
            // It had an offset (or Z): read again for it, unconverted.
            var withOffset = format is null
                ? DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var offset)
                : DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out offset);
            return withOffset ? offset : null;
        }

        return new DateTimeOffset(at, zone?.GetUtcOffset(at) ?? TimeSpan.Zero);
    }
}

internal sealed class LevelStep(string field, Dictionary<string, string> mapping) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text))
        {
            return null;
        }

        text = text.Trim();
        if (!mapping.TryGetValue(text, out var level))
        {
            level = LogLevels.Normalize(text);
            if (LogLevels.Rank(level) is null)
            {
                return "not a known level";
            }
        }

        applied = true;
        return e.Set(PipelineFields.Level, PipelineValues.String(level));
    }
}
