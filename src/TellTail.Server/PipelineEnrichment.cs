using TellTail.Core.Pipelines;
using TellTail.Core.Redaction;
using TellTail.Data.LookupTables;
using TellTail.Ingest.Pipelines;
using TellTail.Ingest.Redaction;

namespace TellTail.Server;

/// <summary>
/// What saving (or testing) a pipeline checks of its enrichment processors beyond their own settings: that a
/// <c>lookup</c>'s table and columns exist, and the warnings: GeoIP databases not loaded on this node, keys that repeat in
/// a lookup's key column, and values derived from a field that redaction masks or drops stored where no rule redacts them.
/// </summary>
public sealed class PipelineEnrichment(LookupTableService service, LookupTableCache cache, GeoIpDatabases geoIp)
{
    /// <summary>Every lookup table (without contents), by name.</summary>
    public async Task<IReadOnlyDictionary<string, LookupTableInfo>> TablesAsync(CancellationToken cancellationToken) =>
        (await service.ListAsync(cancellationToken)).ToDictionary(t => t.Name, StringComparer.Ordinal);

    /// <summary>Why the lookup processor can't use <paramref name="tables"/> (its setting and the message), or null.</summary>
    public static (string Setting, string Message)? CheckLookup(LookupProcessor lookup, IReadOnlyDictionary<string, LookupTableInfo> tables)
    {
        var name = lookup.Table.Trim();
        if (!tables.TryGetValue(name, out var table))
        {
            return ("table", $"There is no lookup table named {name}: upload it first (Settings › Lookup tables).");
        }

        var key = lookup.KeyColumn.Trim();
        if (!table.Columns.Contains(key, StringComparer.Ordinal))
        {
            return ("keyColumn", $"Table {name} has no column {key}; its columns are {string.Join(", ", table.Columns)}.");
        }

        var missing = lookup.Columns.Select(c => c.Trim()).Where(c => !table.Columns.Contains(c, StringComparer.Ordinal)).ToList();
        return missing.Count > 0
            ? ("columns", $"Table {name} has no column {string.Join(", ", missing)}; its columns are {string.Join(", ", table.Columns)}.")
            : null;
    }

    /// <summary>The attributes a lookup processor sets with <paramref name="columns"/> (the table's): the prefix and each column copied.</summary>
    public static IEnumerable<string> LookupOutputs(LookupProcessor lookup, IReadOnlyList<string> columns)
    {
        var key = lookup.KeyColumn.Trim();
        var copied = lookup.Columns.Count > 0 ? lookup.Columns.Select(c => c.Trim()) : columns.Where(c => c != key);
        return copied.Distinct(StringComparer.Ordinal).Select(c => lookup.Prefix + c);
    }

    /// <summary>Adds the enrichment processors' warnings, keyed <c>processors[i].setting</c> like the rest.</summary>
    public async Task WarnAsync(
        IReadOnlyList<PipelineProcessor> processors,
        Redactor redactor,
        IReadOnlyDictionary<string, LookupTableInfo> tables,
        Dictionary<string, string[]> warnings,
        CancellationToken cancellationToken)
    {
        if (processors.Any(p => p is LookupProcessor))
        {
            await cache.RefreshAsync(cancellationToken);
        }

        for (var i = 0; i < processors.Count; i++)
        {
            var key = $"processors[{i}]";
            switch (processors[i])
            {
                case GeoIpProcessor p:
                    if (geoIp.Problem() is { } problem)
                    {
                        Add(warnings, $"{key}.type", problem);
                    }

                    Redacted(p.Field, [PipelineCompiler.EnrichmentTarget(p.Field, p.Target, GeoIpProcessor.TargetSuffix)], "the location and network looked up from it are");
                    break;
                case UserAgentProcessor p:
                    Redacted(p.Field, [PipelineCompiler.EnrichmentTarget(p.Field, p.Target, UserAgentProcessor.TargetSuffix)], "the browser, system and device parsed from it are");
                    break;
                case LookupProcessor p when tables.TryGetValue(p.Table.Trim(), out var table):
                    Redacted(p.Field, [.. LookupOutputs(p, table.Columns)], "the columns looked up with it are");
                    if (cache.Get(table.Name) is { } data && data.ColumnIndex(p.KeyColumn.Trim()) is var column and >= 0
                        && data.Duplicates(column, p.IgnoreCase) is var repeats and > 0)
                    {
                        Add(
                            warnings,
                            $"{key}.keyColumn",
                            $"In table {table.Name}, {repeats} {(repeats == 1 ? "row repeats" : "rows repeat")} an earlier row's {p.KeyColumn.Trim()}"
                                + $"{(p.IgnoreCase ? " (ignoring case)" : "")}: only the first row of each key matches.");
                    }

                    break;
            }

            // Pipelines run before redaction, which matches properties by name: what is derived from a redacted field and
            // stored under a name no rule matches is stored unredacted (see SecretWarnings for renames and copies).
            void Redacted(string field, IReadOnlyList<string> outputs, string what)
            {
                var source = field.Trim();
                if (PipelineFields.BuiltIn(source) is not null || redactor.ActionFor(source) is not { } action)
                {
                    return;
                }

                var unmatched = outputs.Where(o => redactor.ActionFor(o) is null).ToList();
                if (unmatched.Count > 0)
                {
                    var redacts = action == RedactionAction.Drop ? "drops" : "masks";
                    Add(
                        warnings,
                        $"{key}.field",
                        $"Redaction {redacts} {source}, but no rule matches {string.Join(", ", unmatched)}: {what} stored unredacted. Add a rule for "
                            + $"{(unmatched.Count == 1 ? "it" : "them")}, or remove the processor if they shouldn't be kept.");
                }
            }
        }
    }

    private static void Add(Dictionary<string, string[]> warnings, string key, string message) =>
        warnings[key] = warnings.TryGetValue(key, out var existing) ? [.. existing, message] : [message];
}
