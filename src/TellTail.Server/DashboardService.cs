using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Computed;
using TellTail.Data.Dashboards;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>A dashboard as submitted for create or update; the panel list replaces the saved one, in order.</summary>
/// <param name="Version">On update, the version the edit started from: a save over a newer one is refused (409). Null skips the check.</param>
public sealed record DashboardInput(
    string? Title, string? TimeRange, string? RefreshInterval, IReadOnlyList<PanelInput?>? Panels, int? Version = null);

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

/// <summary>Validates and stores dashboards. Every panel query must parse as a TQL aggregate.</summary>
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
        if (Apply(input, dashboard, await db.LoadComputedFieldsAsync(cancellationToken)) is { } errors)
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
            CreatedAt = dashboard.CreatedAt,
            UpdatedAt = dashboard.UpdatedAt,
            Version = dashboard.Version,
        };
        if (Apply(input, dashboard, await db.LoadComputedFieldsAsync(cancellationToken)) is { } errors)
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

    private static bool UsesComputedFields(DashboardInput input) =>
        ComputedFieldStore.UseComputedFields(input.Panels?.Select(p => p?.Query) ?? []);

    /// <summary>False if it doesn't exist.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        await db.Dashboards.Where(d => d.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>Copies valid input onto <paramref name="dashboard"/>; returns the errors instead if any field is invalid.</summary>
    private static Dictionary<string, string[]>? Apply(DashboardInput input, Dashboard dashboard, ComputedFields computed)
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

        var inputs = input.Panels ?? [];
        if (inputs.Count > Dashboard.MaxPanels)
        {
            errors["panels"] = [$"A dashboard holds at most {Dashboard.MaxPanels} panels."];
        }

        var panels = new List<DashboardPanel>();
        for (var i = 0; i < inputs.Count && i < Dashboard.MaxPanels; i++)
        {
            if (Panel(inputs[i], $"panels[{i.ToString(CultureInfo.InvariantCulture)}]", errors, computed) is { } panel)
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
        return null;
    }

    private static DashboardPanel? Panel(PanelInput? input, string key, Dictionary<string, string[]> errors, ComputedFields computed)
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
                if (TqlParser.IsMetric(query))
                {
                    TqlParser.ParseMetric(query);
                }
                else
                {
                    TqlParser.ParseAggregate(query, computed);
                }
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
