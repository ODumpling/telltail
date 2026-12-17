using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Computed;
using TellTail.Data.Dashboards;
using TellTail.Data.LookupTables;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>A dashboard as submitted for create or update; the panel list replaces the saved one, in order.</summary>
/// <param name="Version">On update, the version the edit started from: a save over a newer one is refused (409). Null skips the check.</param>
/// <param name="Variables">
/// The variables, in order, replacing the saved ones; null (left out): none on create, the saved ones kept on update (so
/// a client that doesn't know variables keeps them).
/// </param>
public sealed record DashboardInput(
    string? Title, string? TimeRange, string? RefreshInterval, IReadOnlyList<PanelInput?>? Panels, int? Version = null,
    IReadOnlyList<VariableInput?>? Variables = null);

/// <summary>A dashboard variable as submitted (see <see cref="DashboardVariable"/>).</summary>
/// <param name="Kind"><c>text</c>, <c>list</c> or <c>query</c>.</param>
/// <param name="Options">A list's values; ignored for the other kinds.</param>
/// <param name="Query">A query variable's TQL; ignored for the other kinds.</param>
/// <param name="Multi">List and query: more than one value can be picked; ignored for text.</param>
/// <param name="IncludeAll">List and query: offer All; ignored for text.</param>
public sealed record VariableInput(
    string? Name,
    string? Kind,
    string? Label = null,
    IReadOnlyList<string?>? Options = null,
    string? Query = null,
    bool? Multi = null,
    bool? IncludeAll = null,
    IReadOnlyList<string?>? Default = null);

/// <param name="Visualization">One of <see cref="DashboardService.Visualizations"/>.</param>
/// <param name="Options">How the result is drawn; null or left out: the defaults.</param>
public sealed record PanelInput(string? Title, string? Query, string? Visualization, int? Width, int? Height, PanelOptionsInput? Options = null);

/// <summary>A panel's drawing options as submitted; every one is optional (see <see cref="PanelOptions"/>).</summary>
/// <param name="Orientation"><c>horizontal</c> or <c>vertical</c>.</param>
/// <param name="Limit">A whole number, taken as any number so a fractional or huge one is a field error rather than an unreadable body.</param>
public sealed record PanelOptionsInput(
    bool? Donut = null,
    string? Orientation = null,
    double? Limit = null,
    double? Min = null,
    double? Max = null,
    string? Unit = null,
    IReadOnlyList<string?>? Colors = null,
    IReadOnlyList<ThresholdInput?>? Thresholds = null);

public sealed record ThresholdInput(double? Value, string? Color);

/// <summary>
/// Validates and stores dashboards. Every panel query must parse as a TQL aggregate or metric query, naming only the
/// dashboard's variables.
/// </summary>
public sealed class DashboardService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>Relative ranges a dashboard may default to (the web app's presets).</summary>
    public static readonly string[] TimeRanges = ["5m", "15m", "1h", "4h", "24h", "7d", "30d"];

    public static readonly string[] RefreshIntervals = ["10s", "30s", "1m", "5m", "15m", "30m", "1h"];

    /// <summary>Panel visualizations, as the API spells them.</summary>
    public static readonly string[] Visualizations = [.. Enum.GetValues<PanelVisualization>().Select(Name)];

    /// <summary><see cref="PanelVisualization.Chart"/> → <c>chart</c>.</summary>
    public static string Name(PanelVisualization visualization) => visualization.ToString().ToLowerInvariant();

    /// <summary><see cref="BarOrientation.Horizontal"/> → <c>horizontal</c>.</summary>
    public static string Name(BarOrientation orientation) => orientation.ToString().ToLowerInvariant();

    /// <summary><see cref="VariableKind.Text"/> → <c>text</c>.</summary>
    public static string Name(VariableKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>Variable kinds, as the API spells them.</summary>
    public static readonly string[] VariableKinds = [.. Enum.GetValues<VariableKind>().Select(Name)];

    /// <summary>The variables a saved query may name, to check it: their values are only known when it runs.</summary>
    public static QueryVariables Variables(IEnumerable<DashboardVariable> variables) => QueryVariables.Named(variables.Select(v => v.Name));

    /// <summary>
    /// Parses a panel's (or query variable's) query as it is saved: a metric query, or else an aggregate, naming
    /// <paramref name="variables"/>, each set to All (so checked with values standing for any, see
    /// <see cref="QueryVariables"/>); then with the values the dashboard starts with, as the web app picks them (of
    /// <paramref name="definitions"/>, those the query uses): a variable's default, else a fixed list's first value where
    /// it offers no All (the others All). A list without All can only be given its own values, and starts with one of
    /// them, so a query that parses with that one parses with some value it lists. At most two parses, then (and one more
    /// per variable to name the one that fails).
    /// </summary>
    /// <exception cref="TqlException">It doesn't parse.</exception>
    public static void ParseQuery(string query, ComputedFields computed, QueryVariables variables, IEnumerable<DashboardVariable>? definitions = null, QueryLookups? lookups = null)
    {
        Parse(variables);
        var used = TqlParser.VariableReferences(query).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var starts = new List<(DashboardVariable Variable, IReadOnlyList<string> Values)>();
        foreach (var variable in definitions ?? [])
        {
            if (!used.Contains(variable.Name) || !variables.Names.Contains(variable.Name, StringComparer.OrdinalIgnoreCase)
                || starts.Any(s => s.Variable.Name.Equals(variable.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (variable.Default.Count > 0)
            {
                starts.Add((variable, variable.Multi ? variable.Default : [variable.Default[0]]));
            }
            else if (variable is { Kind: VariableKind.List, IncludeAll: false, Options.Count: > 0 })
            {
                starts.Add((variable, [variable.Options[0]]));
            }
        }

        if (starts.Count == 0)
        {
            return;
        }

        try
        {
            Parse(With(starts));
        }
        catch (TqlException together)
        {
            // The first variable that fails on its own (the others All), to name it; else they fail only together.
            foreach (var (variable, values) in starts)
            {
                if ((starts.Count == 1 ? together : Fails([(variable, values)])) is { } alone)
                {
                    var which = variable.Default.Count > 0 ? "its default" : "its first value (it has no default, and no All)";
                    throw new TqlException(
                        $"{{{{{variable.Name}}}}} starts with {which}, {Quote(values)}, and this query fails with it: {alone.Message}",
                        alone.Span);
                }
            }

            // At most MaxNamed variables, then how many more (each a multi-select list could name many values).
            var named = string.Join(", ", starts.Take(MaxNamed).Select(s => $"{{{{{s.Variable.Name}}}}} = {Quote(s.Values)}"))
                + (starts.Count > MaxNamed ? $" and {starts.Count - MaxNamed} more" : "");
            throw new TqlException(
                $"This query fails with the values the dashboard starts with ({named}): {together.Message}",
                together.Span);
        }

        void Parse(QueryVariables given)
        {
            if (TqlParser.IsMetric(query))
            {
                TqlParser.ParseMetric(query, given);
            }
            else
            {
                TqlParser.ParseAggregate(query, computed, given, lookups);
            }
        }

        TqlException? Fails(IEnumerable<(DashboardVariable Variable, IReadOnlyList<string> Values)> given)
        {
            try
            {
                Parse(With(given));
                return null;
            }
            catch (TqlException ex)
            {
                return ex;
            }
        }

        // The variables, these with their starting values (the others All). Names and values were checked when saved,
        // but a refusal is still the query's error, never a 500.
        QueryVariables With(IEnumerable<(DashboardVariable Variable, IReadOnlyList<string> Values)> given)
        {
            var values = variables.Names.ToDictionary(n => n, n => (IReadOnlyList<string>?)null, StringComparer.OrdinalIgnoreCase);
            foreach (var (variable, list) in given)
            {
                values[variable.Name] = list;
            }

            return QueryVariables.Problem(values) is { } problem
                ? throw new TqlException(problem, default)
                : QueryVariables.Of(values);
        }
    }

    // The variables a message that they fail together names, at most.
    private const int MaxNamed = 5;

    /// <summary>Values for a message: quoted, each cut to 40 characters, at most three then how many more.</summary>
    private static string Quote(IReadOnlyList<string> values)
    {
        var shown = values.Take(3).Select(v => $"'{(v.Length > 40 ? v[..40] + "…" : v)}'");
        return string.Join(", ", shown) + (values.Count > 3 ? $" and {values.Count - 3} more" : "");
    }

    public async Task<IReadOnlyList<Dashboard>> ListAsync(CancellationToken cancellationToken = default) =>
        (await db.Dashboards.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id).ToList();

    public Task<Dashboard?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.Dashboards.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, cancellationToken);

    /// <summary>The new dashboard, or the field errors.</summary>
    public async Task<(Dashboard? Dashboard, Dictionary<string, string[]>? Errors)> CreateAsync(
        DashboardInput input, CancellationToken cancellationToken = default)
    {
        // One that uses computed fields is checked and saved holding their lock, so none it uses goes meanwhile.
        await using var locked = UsesComputedFields(input) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        var now = time.GetUtcNow();
        var dashboard = new Dashboard { Title = "", CreatedAt = now };
        if (Apply(input, dashboard, await db.LoadComputedFieldsAsync(cancellationToken), await db.LoadLookupColumnsAsync(Queries(input), cancellationToken)) is { } errors)
        {
            return (null, errors);
        }

        dashboard.UpdatedAt = now;
        db.Dashboards.Add(dashboard);
        await db.SaveChangesAsync(cancellationToken);
        if (locked is not null)
        {
            await locked.CommitAsync(cancellationToken);
        }

        return (dashboard, null);
    }

    /// <summary>
    /// The dashboard as read for this update (for the audit entry) and as saved, or the field errors; <c>Conflict</c> if
    /// it was saved meanwhile (since <see cref="DashboardInput.Version"/>, or by a concurrent save); all null (and no
    /// conflict) if it doesn't exist.
    /// </summary>
    public async Task<(Dashboard? Before, Dashboard? Dashboard, Dictionary<string, string[]>? Errors, bool Conflict)> UpdateAsync(
        int id, DashboardInput input, CancellationToken cancellationToken = default)
    {
        await using var locked = UsesComputedFields(input) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        var dashboard = await db.Dashboards.SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (dashboard is null)
        {
            return (null, null, null, false);
        }

        if (input.Version is { } version && version != dashboard.Version)
        {
            return (null, null, null, true);
        }

        // As read for this update, for the audit entry (Apply replaces the panel list, it doesn't change it).
        var before = new Dashboard
        {
            Id = dashboard.Id,
            Title = dashboard.Title,
            TimeRange = dashboard.TimeRange,
            RefreshInterval = dashboard.RefreshInterval,
            Panels = dashboard.Panels,
            Variables = dashboard.Variables,
            CreatedAt = dashboard.CreatedAt,
            UpdatedAt = dashboard.UpdatedAt,
            Version = dashboard.Version,
        };
        if (Apply(input, dashboard, await db.LoadComputedFieldsAsync(cancellationToken), await db.LoadLookupColumnsAsync(Queries(input), cancellationToken)) is { } errors)
        {
            return (null, null, errors, false);
        }

        // Saved only where the version is still the one read above.
        dashboard.UpdatedAt = time.GetUtcNow();
        dashboard.Version++;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return (null, null, null, true);
        }

        if (locked is not null)
        {
            await locked.CommitAsync(cancellationToken);
        }

        return (before, dashboard, null, false);
    }

    private static bool UsesComputedFields(DashboardInput input) => ComputedFieldStore.UseComputedFields(Queries(input));

    // The queries of the input's panels and variables (left out: none).
    private static string?[] Queries(DashboardInput input) => [.. input.Panels?.Select(p => p?.Query) ?? [], .. input.Variables?.Select(v => v?.Query) ?? []];

    /// <summary>False if it doesn't exist.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        await db.Dashboards.Where(d => d.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>Copies valid input onto <paramref name="dashboard"/>; returns the errors instead if any field is invalid.</summary>
    private static Dictionary<string, string[]>? Apply(DashboardInput input, Dashboard dashboard, ComputedFields computed, QueryLookups lookups)
    {
        var errors = new Dictionary<string, string[]>();

        var title = ValidTitle(input.Title);
        if (title is null)
        {
            errors["title"] = [$"Enter a title of 1–{Dashboard.MaxTitleLength} characters."];
        }

        var range = string.IsNullOrWhiteSpace(input.TimeRange) ? null : input.TimeRange.Trim();
        if (range is not null && !TimeRanges.Contains(range))
        {
            errors["timeRange"] = [$"Choose one of {string.Join(", ", TimeRanges)}, or none for all time."];
        }

        var refresh = string.IsNullOrWhiteSpace(input.RefreshInterval) ? null : input.RefreshInterval.Trim();
        if (refresh is not null && !RefreshIntervals.Contains(refresh))
        {
            errors["refreshInterval"] = [$"Choose one of {string.Join(", ", RefreshIntervals)}, or none."];
        }

        // Left out on update: the saved ones (re-checked, so a panel can't name one that doesn't exist).
        var variables = input.Variables is null ? dashboard.Variables : VariableList(input.Variables, errors, computed, lookups);

        var inputs = input.Panels ?? [];
        if (inputs.Count > Dashboard.MaxPanels)
        {
            errors["panels"] = [$"A dashboard holds at most {Dashboard.MaxPanels} panels."];
        }

        // Panel queries may name every variable (one that is invalid too: its own error is the one to fix), of the most
        // a dashboard holds (past that, the count is the error).
        var named = input.Variables is null ? Variables(variables) : ValidNames(input.Variables.Take(DashboardVariable.MaxVariables));
        var panels = new List<DashboardPanel>();
        for (var i = 0; i < inputs.Count && i < Dashboard.MaxPanels; i++)
        {
            if (Panel(inputs[i], $"panels[{i.ToString(CultureInfo.InvariantCulture)}]", errors, computed, lookups, named, variables) is { } panel)
            {
                panels.Add(panel);
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        dashboard.Title = title!;
        dashboard.TimeRange = range;
        dashboard.RefreshInterval = refresh;
        dashboard.Panels = panels;
        dashboard.Variables = [.. variables];
        return null;
    }

    /// <summary>The valid variables of <paramref name="inputs"/>, adding errors (keyed <c>variables[i].field</c>) for the others.</summary>
    private static List<DashboardVariable> VariableList(IReadOnlyList<VariableInput?> inputs, Dictionary<string, string[]> errors, ComputedFields computed, QueryLookups lookups)
    {
        if (inputs.Count > DashboardVariable.MaxVariables)
        {
            errors["variables"] = [$"A dashboard holds at most {DashboardVariable.MaxVariables} variables."];
        }

        var variables = new List<DashboardVariable>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < inputs.Count && i < DashboardVariable.MaxVariables; i++)
        {
            var key = $"variables[{i.ToString(CultureInfo.InvariantCulture)}]";
            var count = errors.Count;

            // A query variable may name the ones before it.
            var variable = Variable(inputs[i], key, errors, computed, lookups, ValidNames(inputs.Take(i)), variables);
            if (inputs[i]?.Name?.Trim() is { } name && QueryVariables.IsValidName(name) && !names.Add(name))
            {
                errors[$"{key}.name"] = [$"Another variable is called {name}; give each a different name (ignoring case)."];
            }
            else if (variable is not null && errors.Count == count)
            {
                variables.Add(variable);
            }
        }

        return variables;
    }

    private static DashboardVariable? Variable(
        VariableInput? input, string key, Dictionary<string, string[]> errors, ComputedFields computed, QueryLookups lookups, QueryVariables earlier, IEnumerable<DashboardVariable> definitions)
    {
        var count = errors.Count;
        input ??= new VariableInput(null, null);

        var name = input.Name?.Trim();
        if (!QueryVariables.IsValidName(name))
        {
            errors[$"{key}.name"] = [$"Enter a name of letters, digits and _, not starting with a digit, at most {QueryVariables.MaxNameLength} characters (queries use it as {{{{name}}}})."];
        }

        var label = input.Label?.Trim();
        if (label is { Length: > DashboardVariable.MaxLabelLength } || label?.Any(char.IsControl) == true)
        {
            errors[$"{key}.label"] = [$"Use at most {DashboardVariable.MaxLabelLength} characters, with no control characters."];
        }

        var kindName = input.Kind?.Trim().ToLowerInvariant();
        VariableKind? kind = Enum.GetValues<VariableKind>().Where(k => Name(k) == kindName).Select(k => (VariableKind?)k).FirstOrDefault();
        if (kind is null)
        {
            errors[$"{key}.kind"] = [$"Choose one of {string.Join(", ", VariableKinds)}."];
        }

        var variable = new DashboardVariable
        {
            Name = name ?? "",
            Label = string.IsNullOrEmpty(label) ? null : label,
            Kind = kind ?? VariableKind.Text,
            Multi = kind is not VariableKind.Text && input.Multi == true,
            IncludeAll = kind is not VariableKind.Text && input.IncludeAll == true,
        };

        if (kind == VariableKind.List)
        {
            var options = input.Options ?? [];
            if (options.Count is 0 or > DashboardVariable.MaxOptions)
            {
                errors[$"{key}.options"] = [$"Enter 1 to {DashboardVariable.MaxOptions} values to choose from."];
            }
            else
            {
                for (var i = 0; i < options.Count; i++)
                {
                    if (ValueProblem(options[i], allowEmpty: false) is { } problem)
                    {
                        errors[$"{key}.options[{i.ToString(CultureInfo.InvariantCulture)}]"] = [problem];
                    }
                    else if (variable.Options.Contains(options[i]!, StringComparer.Ordinal))
                    {
                        errors[$"{key}.options[{i.ToString(CultureInfo.InvariantCulture)}]"] = ["This value is listed already; list each once."];
                    }
                    else
                    {
                        variable.Options.Add(options[i]!);
                    }
                }
            }
        }

        if (kind == VariableKind.Query)
        {
            var query = input.Query?.Trim() ?? "";
            if (query.Length == 0)
            {
                errors[$"{key}.query"] = ["Enter a query whose first column holds the values, such as select count(*) group by @Service."];
            }
            else if (query.Length > DashboardPanel.MaxQueryLength)
            {
                errors[$"{key}.query"] = [$"Use at most {DashboardPanel.MaxQueryLength} characters."];
            }
            else
            {
                try
                {
                    ParseQuery(query, computed, earlier, definitions, lookups);
                    variable.Query = query;
                }
                catch (TqlException ex)
                {
                    errors[$"{key}.query"] = [ex.Message];
                }
            }
        }

        var defaults = input.Default ?? [];
        if (defaults.Count > (variable.Multi ? DashboardVariable.MaxOptions : 1))
        {
            errors[$"{key}.default"] = [variable.Multi ? $"Choose at most {DashboardVariable.MaxOptions} values." : "Choose one value, or none."];
        }
        else
        {
            for (var i = 0; i < defaults.Count; i++)
            {
                var value = defaults[i];
                var at = $"{key}.default[{i.ToString(CultureInfo.InvariantCulture)}]";
                if (ValueProblem(value, allowEmpty: kind == VariableKind.Text) is { } problem)
                {
                    errors[at] = [problem];
                }
                else if (kind == VariableKind.List && !variable.Options.Contains(value!, StringComparer.Ordinal) && !errors.ContainsKey($"{key}.options"))
                {
                    errors[at] = ["Choose one of the values listed."];
                }
                else if (variable.Default.Contains(value!, StringComparer.Ordinal))
                {
                    errors[at] = ["This value is chosen already."];
                }
                // An empty text box is no value (All).
                else if (value!.Length > 0)
                {
                    variable.Default.Add(value);
                }
            }
        }

        return errors.Count > count ? null : variable;
    }

    /// <summary>The variables of these inputs whose names are valid, to check queries against.</summary>
    private static QueryVariables ValidNames(IEnumerable<VariableInput?> inputs) =>
        QueryVariables.Named(inputs.Select(v => v?.Name?.Trim()).OfType<string>().Where(n => QueryVariables.IsValidName(n)));

    /// <summary>What is wrong with a variable's option or default value, or null.</summary>
    private static string? ValueProblem(string? value, bool allowEmpty) =>
        value is null || (value.Length == 0 && !allowEmpty) ? "Enter a value."
        : value.Length > DashboardVariable.MaxValueLength ? $"Use at most {DashboardVariable.MaxValueLength} characters."
        : value.Any(char.IsControl) ? "Use no control characters (such as line breaks)."
        : null;

    private static DashboardPanel? Panel(
        PanelInput? input, string key, Dictionary<string, string[]> errors, ComputedFields computed, QueryLookups lookups, QueryVariables variables, IEnumerable<DashboardVariable> definitions)
    {
        var count = errors.Count;
        input ??= new PanelInput(null, null, null, null, null);

        var title = ValidTitle(input.Title);
        if (title is null)
        {
            errors[$"{key}.title"] = [$"Enter a title of 1–{Dashboard.MaxTitleLength} characters."];
        }

        var query = input.Query?.Trim() ?? "";
        if (query.Length > DashboardPanel.MaxQueryLength)
        {
            errors[$"{key}.query"] = [$"Use at most {DashboardPanel.MaxQueryLength} characters."];
        }
        else
        {
            try
            {
                ParseQuery(query, computed, variables, definitions, lookups);
            }
            catch (TqlException ex)
            {
                errors[$"{key}.query"] = [ex.Message];
            }
        }

        var name = input.Visualization?.Trim().ToLowerInvariant();
        PanelVisualization? visualization = Enum.GetValues<PanelVisualization>().Where(v => Name(v) == name).Select(v => (PanelVisualization?)v).FirstOrDefault();
        if (visualization is null)
        {
            errors[$"{key}.visualization"] = [$"Choose one of {string.Join(", ", Visualizations)}."];
        }

        var options = Options(input.Options, $"{key}.options", errors);

        if (input.Width is not (>= 1 and <= DashboardPanel.Columns))
        {
            errors[$"{key}.width"] = [$"Enter a width of 1–{DashboardPanel.Columns} columns."];
        }

        if (input.Height is not (>= 1 and <= DashboardPanel.MaxHeight))
        {
            errors[$"{key}.height"] = [$"Enter a height of 1–{DashboardPanel.MaxHeight} rows."];
        }

        return errors.Count > count
            ? null
            : new DashboardPanel
            {
                Title = title!,
                Query = query,
                Visualization = visualization!.Value,
                Width = input.Width!.Value,
                Height = input.Height!.Value,
                Options = options,
            };
    }

    /// <summary>The options to save (null when none is set), adding any errors under <paramref name="key"/>.</summary>
    private static PanelOptions? Options(PanelOptionsInput? input, string key, Dictionary<string, string[]> errors)
    {
        if (input is null)
        {
            return null;
        }

        // A full pie (donut false) is the default, so it's saved as unset.
        var options = new PanelOptions { Donut = input.Donut == true ? true : null, Min = input.Min, Max = input.Max };

        var orientation = input.Orientation?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(orientation))
        {
            options.Orientation = Enum.GetValues<BarOrientation>().Where(o => Name(o) == orientation).Select(o => (BarOrientation?)o).FirstOrDefault();
            if (options.Orientation is null)
            {
                errors[$"{key}.orientation"] = ["Choose horizontal or vertical."];
            }
        }

        if (input.Limit is { } limit)
        {
            if (limit is >= 1 and <= PanelOptions.MaxLimit && Math.Floor(limit) == limit)
            {
                options.Limit = (int)limit;
            }
            else
            {
                errors[$"{key}.limit"] = [$"Enter a whole number from 1 to {PanelOptions.MaxLimit}."];
            }
        }

        if (input.Min is { } min && !double.IsFinite(min))
        {
            errors[$"{key}.min"] = ["Enter a number."];
        }

        if (input.Max is { } max && !double.IsFinite(max))
        {
            errors[$"{key}.max"] = ["Enter a number."];
        }
        // Against the minimum the gauge draws from: 0 when none is set.
        else if (input.Max is { } high && (input.Min ?? 0) is var low && double.IsFinite(low) && high <= low)
        {
            errors[$"{key}.max"] = [input.Min is null ? "Make the maximum larger than the minimum (0 when not set)." : "Make the maximum larger than the minimum."];
        }

        var unit = input.Unit?.Trim();
        if (unit is { Length: > PanelOptions.MaxUnitLength })
        {
            errors[$"{key}.unit"] = [$"Use at most {PanelOptions.MaxUnitLength} characters."];
        }
        // Control characters, and the bidirectional ones that would reorder the text around it. Other invisible
        // formatting characters are allowed: joiners make emoji sequences and some scripts' words.
        else if (unit?.Any(c => char.IsControl(c) || IsBidiControl(c)) == true)
        {
            errors[$"{key}.unit"] = ["Use visible characters only: no control or text direction characters."];
        }

        options.Unit = string.IsNullOrEmpty(unit) ? null : unit;

        var colors = input.Colors ?? [];
        if (colors.Count > PanelOptions.MaxColors)
        {
            errors[$"{key}.colors"] = [$"Choose at most {PanelOptions.MaxColors} colours."];
        }
        else
        {
            for (var i = 0; i < colors.Count; i++)
            {
                if (PanelColors.Normalize(colors[i]) is { } color)
                {
                    options.Colors.Add(color);
                }
                else
                {
                    errors[$"{key}.colors[{i.ToString(CultureInfo.InvariantCulture)}]"] = [ColorError];
                }
            }
        }

        var thresholds = input.Thresholds ?? [];
        if (thresholds.Count > PanelOptions.MaxThresholds)
        {
            errors[$"{key}.thresholds"] = [$"Add at most {PanelOptions.MaxThresholds} thresholds."];
        }
        else
        {
            // The last finite value, kept when its colour is wrong too, so the order is checked (and reported) as well.
            double? previous = null;
            for (var i = 0; i < thresholds.Count; i++)
            {
                var at = $"{key}.thresholds[{i.ToString(CultureInfo.InvariantCulture)}]";
                var threshold = thresholds[i];
                if (threshold?.Value is not { } value || !double.IsFinite(value))
                {
                    errors[$"{at}.value"] = ["Enter a number."];
                }
                else
                {
                    if (previous is { } before && value <= before)
                    {
                        errors[$"{at}.value"] = ["Enter thresholds from lowest to highest, each larger than the one before."];
                    }

                    previous = value;
                }

                var color = PanelColors.Normalize(threshold?.Color);
                if (color is null)
                {
                    errors[$"{at}.color"] = [ColorError];
                }

                if (threshold?.Value is { } v && double.IsFinite(v) && color is not null)
                {
                    options.Thresholds.Add(new PanelThreshold { Value = v, Color = color });
                }
            }
        }

        // Nothing set is the same as no options: saved as none, so it reads back (and exports) as before.
        return options is { Donut: null, Orientation: null, Limit: null, Min: null, Max: null, Unit: null, Colors: [], Thresholds: [] }
            ? null
            : options;
    }

    /// <summary>Marks and embeddings that change the direction text is laid out in: LRM, RLM, ALM, LRE–RLO, LRI–PDI.</summary>
    private static bool IsBidiControl(char c) =>
        c is '\u200E' or '\u200F' or '\u061C' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static readonly string ColorError = $"Choose one of {string.Join(", ", PanelColors.Names)}, or #rrggbb.";

    private static string? ValidTitle(string? value)
    {
        var title = value?.Trim() ?? "";
        return title.Length == 0 || title.Length > Dashboard.MaxTitleLength || title.Contains('\0') ? null : title;
    }
}
