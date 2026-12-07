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
/// <remarks>
/// What is derived from a redacted field is told apart by how much it can say about a person. A lookup copies whatever
/// its table holds for the key (a user id's email, name, team), so it is a warning saying to add a rule or remove it. A
/// geoip location (a city's centre, the network) and parsed user agent parts (browser, system, device model) are coarse,
/// and keeping them while the address or the header is masked is a common privacy setup: for those the message only says
/// what is stored, without asking for a change.
/// </remarks>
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
        // One temporary view per table, so lookups on it by the same key column (and case) build one index for this call.
        var views = new Dictionary<string, LookupTableData?>(StringComparer.Ordinal);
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

                    Coarse(p.Field, PipelineCompiler.EnrichmentTarget(p.Field, p.Target, GeoIpProcessor.TargetSuffix), "the approximate location and network looked up from it");
                    break;
                case UserAgentProcessor p:
                    Coarse(p.Field, PipelineCompiler.EnrichmentTarget(p.Field, p.Target, UserAgentProcessor.TargetSuffix), "the browser, system and device parsed from it");
                    break;
                case LookupProcessor p when tables.TryGetValue(p.Table.Trim(), out var table):
                    Redacted(p.Field, [.. LookupOutputs(p, table.Columns)], "the columns looked up with it are");
                    if (!views.TryGetValue(table.Name, out var view))
                    {
                        views[table.Name] = view = await cache.GetOrReadAsync(table.Name, cancellationToken);
                    }

                    if (view is { } data && data.ColumnIndex(p.KeyColumn.Trim()) is var column and >= 0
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
                if (Unmatched(field, outputs) is not var (source, redacts, unmatched))
                {
                    return;
                }

                Add(
                    warnings,
                    $"{key}.field",
                    $"Redaction {redacts} {source}, but no rule matches {string.Join(", ", unmatched)}: {what} stored unredacted. Add a rule for "
                        + $"{(unmatched.Count == 1 ? "it" : "them")}, or remove the processor if they shouldn't be kept.");
            }

            // Coarse data derived from a redacted field: said, not warned against (see the remarks).
            void Coarse(string field, string output, string what)
            {
                if (Unmatched(field, [output]) is var (source, redacts, _))
                {
                    Add(warnings, $"{key}.field", $"Redaction {redacts} {source}; {what} are stored in {output}.");
                }
            }

            (string Source, string Redacts, List<string> Unmatched)? Unmatched(string field, IReadOnlyList<string> outputs)
            {
                var source = field.Trim();
                if (PipelineFields.BuiltIn(source) is not null || redactor.ActionFor(source) is not { } action)
                {
                    return null;
                }

                var unmatched = outputs.Where(o => redactor.ActionFor(o) is null).ToList();
                return unmatched.Count == 0 ? null : (source, action == RedactionAction.Drop ? "drops" : "masks", unmatched);
            }
        }
    }

    private static void Add(Dictionary<string, string[]> warnings, string key, string message) =>
        warnings[key] = warnings.TryGetValue(key, out var existing) ? [.. existing, message] : [message];
}
