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

/// <param name="Visualization"><c>chart</c>, <c>table</c> or <c>value</c>.</param>
public sealed record PanelInput(string? Title, string? Query, string? Visualization, int? Width, int? Height);

/// <summary>Validates and stores dashboards. Every panel query must parse as a TQL aggregate.</summary>
public sealed class DashboardService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>Relative ranges a dashboard may default to (the web app's presets).</summary>
    public static readonly string[] TimeRanges = ["5m", "15m", "1h", "4h", "24h", "7d", "30d"];

    public static readonly string[] RefreshIntervals = ["10s", "30s", "1m", "5m", "15m", "30m", "1h"];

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

        PanelVisualization? visualization = input.Visualization?.Trim().ToLowerInvariant() switch
        {
            "chart" => PanelVisualization.Chart,
            "table" => PanelVisualization.Table,
            "value" => PanelVisualization.Value,
            _ => null,
        };
        if (visualization is null)
        {
            errors[$"{key}.visualization"] = ["Choose chart, table or value."];
        }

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
            };
    }

    private static string? ValidTitle(string? value)
    {
        var title = value?.Trim() ?? "";
        return title.Length == 0 || title.Length > Dashboard.MaxTitleLength || title.Contains('\0') ? null : title;
    }
}
