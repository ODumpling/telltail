using Microsoft.EntityFrameworkCore;
using TellTail.Alerts;
using TellTail.Data;
using TellTail.Data.Computed;
using TellTail.Data.LookupTables;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// A computed field as submitted for create or update. <c>Kind</c> is <c>regex</c> (<c>Source</c> and <c>Pattern</c>) or
/// <c>expression</c> (<c>Expression</c>); the other kind's inputs are ignored. <c>Description</c> blank = none.
/// </summary>
public sealed record ComputedFieldInput(
    string? Name, string? Kind, string? Source = null, string? Pattern = null, string? Expression = null, string? Description = null);

/// <summary>
/// The outcome of a change: the field as saved (and as it was, for an update), or why not: field <c>Errors</c> (with
/// where in each input, <c>Spans</c>), or a <c>Conflict</c> (it is in use). All null: no such field.
/// </summary>
public sealed record ComputedFieldChange(
    ComputedField? Field,
    ComputedField? Before = null,
    Dictionary<string, string[]>? Errors = null,
    Dictionary<string, TextSpan>? Spans = null,
    string? Conflict = null);

/// <summary>
/// Validates and stores computed fields (<see cref="ComputedField"/>). A field that signals, alert rules or dashboard
/// panels use can't be deleted or renamed, and its definition can't change so that any of them stops parsing: each is
/// refused (a conflict naming them). Saved workspace queries and query history aren't checked, like any query they fail
/// with a clear error when run. Each change holds <see cref="ComputedFieldStore.LockComputedFieldsAsync"/> from its
/// checks to its commit, as do saves of signals, alert rules and dashboards that use computed fields, so neither those
/// checks nor the limit of <see cref="TellTail.Query.ComputedFields.MaxCount"/> fields can race another change.
/// </summary>
public sealed class ComputedFieldService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>Most uses a conflict names; the rest are counted.</summary>
    private const int MaxNamedUses = 10;

    public async Task<IReadOnlyList<ComputedField>> ListAsync(CancellationToken cancellationToken = default) =>
        (await db.ComputedFields.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Id).ToList();

    public Task<ComputedField?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.ComputedFields.AsNoTracking().SingleOrDefaultAsync(f => f.Id == id, cancellationToken);

    public async Task<ComputedFieldChange> CreateAsync(ComputedFieldInput input, CancellationToken cancellationToken = default)
    {
        await using var locked = await db.LockComputedFieldsAsync(cancellationToken);
        if (await db.ComputedFields.CountAsync(cancellationToken) >= TellTail.Query.ComputedFields.MaxCount)
        {
            return new(null, Conflict: $"There are already {TellTail.Query.ComputedFields.MaxCount} computed fields; delete one first.");
        }

        var now = time.GetUtcNow();
        var field = new ComputedField { Name = "", NormalizedName = "", CreatedAt = now, UpdatedAt = now };
        var (errors, spans) = await ApplyAsync(input, field, cancellationToken);
        if (errors is not null)
        {
            return new(null, Errors: errors, Spans: spans);
        }

        db.ComputedFields.Add(field);
        return await SaveAsync(field, null, locked, cancellationToken);
    }

    public async Task<ComputedFieldChange> UpdateAsync(int id, ComputedFieldInput input, CancellationToken cancellationToken = default)
    {
        await using var locked = await db.LockComputedFieldsAsync(cancellationToken);
        var field = await db.ComputedFields.SingleOrDefaultAsync(f => f.Id == id, cancellationToken);
        if (field is null)
        {
            return new(null);
        }

        var before = Copy(field);
        var (errors, spans) = await ApplyAsync(input, field, cancellationToken);
        if (errors is not null)
        {
            return new(null, Errors: errors, Spans: spans);
        }

        if (field.NormalizedName != before.NormalizedName)
        {
            if (await UsesAsync(before.Name, cancellationToken) is { Count: > 0 } uses)
            {
                return new(null, Conflict: $"${before.Name} is in use, so it can't be renamed: {Describe(uses.Select(u => u.What))}. Change them first.");
            }
        }
        else if (field.Definition != before.Definition)
        {
            // Every saved query that uses it must still parse with the new definition.
            var fields = (await db.ComputedFields.AsNoTracking().ToListAsync(cancellationToken))
                .Select(f => f.Id == field.Id ? (field.Name, field.Definition) : (f.Name, f.Definition));
            var updated = new TellTail.Query.ComputedFields(fields);
            var broken = new List<string>();
            foreach (var use in await UsesAsync(field.Name, cancellationToken))
            {
                try
                {
                    use.Parse(updated);
                }
                catch (TqlException ex)
                {
                    broken.Add($"{use.What} ({ex.Message})");
                }
            }

            if (broken.Count > 0)
            {
                return new(null, Conflict: $"With this definition, what uses ${before.Name} would no longer work: {Describe(broken)}. Change them first.");
            }
        }

        field.UpdatedAt = time.GetUtcNow();
        return await SaveAsync(field, before, locked, cancellationToken);
    }

    /// <summary>The field as it was, or a conflict (it is in use); <c>Field</c> null and no conflict: no such field.</summary>
    public async Task<ComputedFieldChange> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var locked = await db.LockComputedFieldsAsync(cancellationToken);
        var field = await db.ComputedFields.SingleOrDefaultAsync(f => f.Id == id, cancellationToken);
        if (field is null)
        {
            return new(null);
        }

        if (await UsesAsync(field.Name, cancellationToken) is { Count: > 0 } uses)
        {
            return new(null, Conflict: $"${field.Name} is in use, so it can't be deleted: {Describe(uses.Select(u => u.What))}. Change them first.");
        }

        db.ComputedFields.Remove(field);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Deleted meanwhile.
            db.ChangeTracker.Clear();
            return new(null);
        }

        await locked.CommitAsync(cancellationToken);
        return new(field);
    }

    // No other change can take the name meanwhile: the lock is held from the name check to the commit.
    private async Task<ComputedFieldChange> SaveAsync(ComputedField field, ComputedField? before, ComputedFieldLock locked, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await locked.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (before is not null)
        {
            db.ChangeTracker.Clear();
            return new(null);
        }

        return new(field, before);
    }

    private Task<bool> NameTakenAsync(string normalized, int id, CancellationToken cancellationToken) =>
        db.ComputedFields.AnyAsync(f => f.NormalizedName == normalized && f.Id != id, cancellationToken);

    private static string Taken(string name) => $"There's already a computed field called ${name} (names ignore case).";

    /// <summary>Copies valid input onto <paramref name="field"/>; returns the errors (and where in each input) instead.</summary>
    private async Task<(Dictionary<string, string[]>? Errors, Dictionary<string, TextSpan>? Spans)> ApplyAsync(
        ComputedFieldInput input, ComputedField field, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var spans = new Dictionary<string, TextSpan>();

        var name = input.Name?.Trim() ?? "";
        if (name.StartsWith('$'))
        {
            name = name[1..];
        }

        if (!TellTail.Query.ComputedFields.IsValidName(name))
        {
            errors["name"] = [$"Use 1–{TellTail.Query.ComputedFields.MaxNameLength} letters, digits and _, not starting with a digit (such as user_id)."];
        }
        else if (await NameTakenAsync(ComputedField.Normalize(name), field.Id, cancellationToken))
        {
            errors["name"] = [Taken(name)];
        }

        ComputedFieldKind? kind = input.Kind?.Trim().ToLowerInvariant() switch
        {
            "regex" => ComputedFieldKind.Regex,
            "expression" => ComputedFieldKind.Expression,
            _ => null,
        };
        string? source = null, pattern = null, expression = null;
        if (kind is null)
        {
            errors["kind"] = ["A kind is regex or expression."];
        }
        else if (kind == ComputedFieldKind.Regex)
        {
            (source, pattern) = (input.Source?.Trim() ?? "", input.Pattern ?? "");
            ValidateRegex(source, pattern, errors, spans);
        }
        else
        {
            expression = input.Expression?.Trim() ?? "";
            Check("expression", expression, errors, spans, "Enter an expression, such as Bytes / 1024.");
        }

        var description = input.Description?.Trim() is { Length: > 0 } d ? d : null;
        if (description is not null && (description.Length > ComputedField.MaxDescriptionLength || description.Contains('\0')))
        {
            errors["description"] = [$"Use at most {ComputedField.MaxDescriptionLength} characters, or leave it empty."];
        }

        if (errors.Count > 0)
        {
            return (errors, spans.Count > 0 ? spans : null);
        }

        field.Name = name;
        field.NormalizedName = ComputedField.Normalize(name);
        field.Kind = kind!.Value;
        field.Source = source;
        field.Pattern = pattern;
        field.Expression = expression;
        field.Description = description;
        return (null, null);
    }

    // The source on its own, then the pattern on its own (so each error points into what was typed), then the two
    // together (extract() takes text, and the definition has a length limit).
    private static void ValidateRegex(string source, string pattern, Dictionary<string, string[]> errors, Dictionary<string, TextSpan> spans)
    {
        Check("source", source, errors, spans, "Enter the text property the pattern reads, such as @Message.");
        if (pattern.Length == 0)
        {
            errors["pattern"] = ["Enter a pattern, such as user=(\\w+)."];
        }
        else if (pattern.Length > TellTail.Query.ComputedFields.MaxDefinitionLength || pattern.Contains('\0'))
        {
            errors["pattern"] = [$"Use at most {TellTail.Query.ComputedFields.MaxDefinitionLength} characters."];
        }
        else
        {
            try
            {
                TqlRegex.CompileExtract(pattern);
            }
            catch (TqlException ex)
            {
                errors["pattern"] = [ex.Message];
                spans["pattern"] = ex.Span;
            }
        }

        if (errors.Count > 0)
        {
            return;
        }

        var definition = TellTail.Query.ComputedFields.RegexDefinition(source, pattern);
        if (definition.Length > TellTail.Query.ComputedFields.MaxDefinitionLength)
        {
            errors["pattern"] = [$"The source and pattern are too long together: a definition is at most {TellTail.Query.ComputedFields.MaxDefinitionLength} characters."];
            return;
        }

        try
        {
            TqlParser.ParseComputedField(definition);
        }
        catch (TqlException ex)
        {
            errors["source"] = [ex.Message];
        }
    }

    private static void Check(string key, string text, Dictionary<string, string[]> errors, Dictionary<string, TextSpan> spans, string empty)
    {
        if (text.Length == 0)
        {
            errors[key] = [empty];
            return;
        }

        try
        {
            TqlParser.ParseComputedField(text);
        }
        catch (TqlException ex)
        {
            errors[key] = [ex.Message];
            spans[key] = ex.Span;
        }
    }

    /// <summary>
    /// The signals, alert rules, dashboard panels and query reports whose queries name <paramref name="name"/> (ignoring case), each
    /// with how to parse its query with a given set of fields.
    /// </summary>
    private async Task<List<(string What, Action<TellTail.Query.ComputedFields> Parse)>> UsesAsync(string name, CancellationToken cancellationToken)
    {
        bool Names(string text) => TqlParser.ComputedFieldReferences(text).Contains(name, StringComparer.OrdinalIgnoreCase);

        var uses = new List<(string What, Action<TellTail.Query.ComputedFields> Parse)>();
        foreach (var signal in (await db.Signals.AsNoTracking().ToListAsync(cancellationToken)).Where(s => Names(s.Filter)).OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            uses.Add(($"signal “{signal.Title}”", computed => TqlParser.Parse(signal.Filter, computed: computed)));
        }

        var rules = await db.AlertRules.AsNoTracking().Select(r => new { r.Title, r.Query }).ToListAsync(cancellationToken);
        foreach (var rule in rules.Where(r => Names(r.Query)).OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            uses.Add(($"alert rule “{rule.Title}”", computed => AlertQuery.Validate(rule.Query, computed)));
        }

        // Dashboard queries are checked as they were saved: with the columns of the lookup tables they name.
        var dashboards = (await db.Dashboards.AsNoTracking().ToListAsync(cancellationToken)).OrderBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        var lookups = await db.LoadLookupColumnsAsync(
            dashboards.SelectMany(d => d.Panels.Select(p => p.Query).Concat(d.Variables.Select(v => v.Query))).Where(q => q is not null && Names(q)),
            cancellationToken);
        foreach (var dashboard in dashboards)
        {
            var variables = DashboardService.Variables(dashboard.Variables);
            foreach (var panel in dashboard.Panels.Where(p => Names(p.Query)))
            {
                uses.Add(($"dashboard “{dashboard.Title}” panel “{panel.Title}”", computed => DashboardService.ParseQuery(panel.Query, computed, variables, dashboard.Variables, lookups)));
            }

            for (var i = 0; i < dashboard.Variables.Count; i++)
            {
                var variable = dashboard.Variables[i];
                if (variable.Query is { } query && Names(query))
                {
                    // Its query may use the variables before it.
                    var before = dashboard.Variables.Take(i).ToList();
                    var earlier = DashboardService.Variables(before);
                    uses.Add(($"dashboard “{dashboard.Title}” variable {variable.Name}", computed => DashboardService.ParseQuery(query, computed, earlier, before, lookups)));
                }
            }
        }

        // Query reports' queries are checked as they run: with the columns of the lookup tables they name.
        var reports = (await db.Reports.AsNoTracking().Where(r => r.Query != null).Select(r => new { r.Title, r.Query }).ToListAsync(cancellationToken))
            .Where(r => Names(r.Query!)).OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        var reportLookups = await db.LoadLookupColumnsAsync(reports.Select(r => r.Query), cancellationToken);
        foreach (var report in reports)
        {
            uses.Add(($"report “{report.Title}”", computed => ReportService.ParseQuery(report.Query!, computed, reportLookups)));
        }

        return uses;
    }

    private static string Describe(IEnumerable<string> items)
    {
        var all = items.ToList();
        var named = string.Join("; ", all.Take(MaxNamedUses));
        return all.Count > MaxNamedUses ? $"{named}; and {all.Count - MaxNamedUses} more" : named;
    }

    private static ComputedField Copy(ComputedField field) => new()
    {
        Id = field.Id,
        Name = field.Name,
        NormalizedName = field.NormalizedName,
        Kind = field.Kind,
        Source = field.Source,
        Pattern = field.Pattern,
        Expression = field.Expression,
        Description = field.Description,
        CreatedAt = field.CreatedAt,
        UpdatedAt = field.UpdatedAt,
    };
}
