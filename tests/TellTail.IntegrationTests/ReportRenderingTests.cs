using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;
using TellTail.Core.Events;
using TellTail.Data.Dashboards;
using TellTail.Query;
using TellTail.Reports;

namespace TellTail.IntegrationTests;

/// <summary>
/// Dashboard reports drawn without a browser (<see cref="DashboardRenderer"/>): every visualization, PNG and PDF, the grid,
/// limits; and a query report's CSV.
/// </summary>
public sealed partial class ReportRenderingTests
{
    private static readonly DateTimeOffset To = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = To.AddHours(-24);
    private static readonly TimeZoneInfo Berlin = ReportSchedule.FindZone("Europe/Berlin", out _)!;

    private static ReportDocument Document(int copies = 1)
    {
        var times = Enumerable.Range(0, 24).Select(i => From.AddHours(i)).ToList();
        var random = new Random(1);
        var chart = new AggregateResult(
            [new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), new ResultColumn("@Service", ColumnType.String, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)],
            [.. times.SelectMany(t => new[] { "api", "web", "worker" }.Select(s => new object?[] { t, s, (double)random.Next(10, 200) }))],
            false);
        var levels = new AggregateResult(
            [new ResultColumn("@Level", ColumnType.String, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)],
            [["Information", 1200.0], ["Warning", 340.0], ["Error", 85.0], ["Debug", 2400.0], ["Fatal", 3.0], ["Verbose", 30.0], ["Trace", 10.0]],
            false);
        var single = new AggregateResult([new ResultColumn("avg(Elapsed)", ColumnType.Number, ColumnKind.Aggregate)], [[123.456]], false);
        var heat = new AggregateResult(
            [new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), new ResultColumn("Elapsed - Elapsed % 100", ColumnType.Number, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)],
            [.. times.SelectMany(t => new[] { 0.0, 100, 200, 300 }.Select(b => new object?[] { t, b, (double)random.Next(0, 50) }))],
            false);
        var places = new AggregateResult(
            [new ResultColumn("geo.country", ColumnType.String, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)],
            [["DE", 10.0], ["NZ", 3.0]],
            false);

        PanelResult R(AggregateResult result) => new(result, From, To, Ordered: false, Partial: false);
        static DashboardPanel P(string title, PanelVisualization visualization, int width, int height, PanelOptions? options = null) =>
            new() { Title = title, Query = "", Visualization = visualization, Width = width, Height = height, Options = options };

        var panels = new List<ReportPanel>();
        for (var i = 0; i < copies; i++)
        {
            panels.AddRange(
            [
                new(P("Requests by service", PanelVisualization.Chart, 8, 2), R(chart), null),
                new(P("Avg latency", PanelVisualization.Value, 4, 1, new PanelOptions { Unit = "ms", Thresholds = [new PanelThreshold { Value = 100, Color = "red" }] }), R(single), null),
                new(P("Latency gauge", PanelVisualization.Gauge, 4, 1, new PanelOptions { Unit = "ms", Max = 500 }), R(single), null),
                new(P("Levels (pie)", PanelVisualization.Pie, 4, 2, new PanelOptions { Donut = true }), R(levels), null),
                new(P("Levels (bar)", PanelVisualization.Bar, 4, 2), R(levels), null),
                new(P("Levels (table)", PanelVisualization.Table, 4, 2), R(levels), null),
                new(P("Latency heatmap", PanelVisualization.Heatmap, 6, 2), R(heat), null),
                new(P("Countries", PanelVisualization.Map, 6, 2), R(places), null),
                new(P("Broken panel", PanelVisualization.Chart, 12, 1), null, "The query ran longer than 30 seconds and was stopped."),
            ]);
        }

        return new ReportDocument("Operations — überblick", ["2026-12-17 09:00 UTC+1 – 2026-12-18 09:00 UTC+1", "Service: api, web   Env: All"], "Scheduled report “Daily ops” · TellTail", Berlin, panels);
    }

    [Fact]
    public void A_dashboard_draws_as_a_png_twice_the_width_of_its_grid()
    {
        var png = DashboardRenderer.RenderPng(Document());
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
        using var bitmap = SKBitmap.Decode(png);
        Assert.Equal((int)(2 * DashboardRenderer.Width), bitmap.Width);
        Assert.True(bitmap.Height > bitmap.Width / 2, $"{bitmap.Width}x{bitmap.Height}");

        // Not blank: the panels drew in several colours.
        var colours = new HashSet<SKColor>();
        for (var y = 0; y < bitmap.Height; y += 7)
        {
            for (var x = 0; x < bitmap.Width; x += 7)
            {
                colours.Add(bitmap.GetPixel(x, y));
            }
        }

        Assert.True(colours.Count > 50, $"{colours.Count} colours");
    }

    [Fact]
    public void A_dashboard_draws_as_a_pdf_of_landscape_pages_with_text()
    {
        var pdf = DashboardRenderer.RenderPdf(Document(copies: 3), To);
        var text = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-", text, StringComparison.Ordinal);
        var pages = PageObject().Matches(text).Count;
        Assert.True(pages >= 3, $"{pages} pages");

        // A4 landscape (842 × 595 points), or taller for a band of panels that doesn't fit.
        var box = MediaBox().Match(text);
        Assert.True(box.Success);
        Assert.Equal("842", box.Groups[1].Value);

        // Text is text (the embedded Inter font), not pictures of it.
        Assert.Contains("/FontFile", text, StringComparison.Ordinal);
        Assert.Contains("Inter", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Panels_fill_the_grid_as_the_dashboard_places_them()
    {
        static DashboardPanel P(int width, int height) => new() { Title = "", Query = "", Width = width, Height = height };

        // 8+4 fill a row; the next 6 starts below the 8, its 2-high neighbour fits beside it; a 12 wraps under both.
        Assert.Equal(
            [(0, 0, 8, 2), (8, 0, 4, 1), (8, 1, 4, 1), (0, 2, 6, 2), (6, 2, 6, 1), (0, 4, 12, 1)],
            DashboardRenderer.Place([P(8, 2), P(4, 1), P(4, 1), P(6, 2), P(6, 1), P(12, 1)]));
    }

    [Fact]
    public void A_png_too_large_to_draw_says_to_send_a_pdf()
    {
        var panel = new DashboardPanel { Title = "Tall", Query = "", Visualization = PanelVisualization.Table, Width = 12, Height = 4 };
        var result = new PanelResult(new AggregateResult([new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)], [[1.0]], false), From, To, false, false);
        var document = new ReportDocument("Huge", [], "", TimeZoneInfo.Utc, [.. Enumerable.Repeat(new ReportPanel(panel, result, null), Dashboard.MaxPanels)]);
        var error = Assert.Throws<ReportTooLargeException>(() => DashboardRenderer.RenderPng(document));
        Assert.Contains("PDF", error.Message, StringComparison.Ordinal);

        // The PDF of it pages fine.
        Assert.True(PageObject().Matches(Encoding.Latin1.GetString(DashboardRenderer.RenderPdf(document, To))).Count > 10);
    }

    [Fact]
    public void Empty_and_failed_panels_still_draw()
    {
        var empty = new AggregateResult([new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)], [], false);
        var panels = Enum.GetValues<PanelVisualization>()
            .Select(v => new ReportPanel(new DashboardPanel { Title = v.ToString(), Query = "", Visualization = v, Width = 3, Height = 1 }, new PanelResult(empty, From, To, false, false), null))
            .Append(new ReportPanel(new DashboardPanel { Title = "Failed", Query = "", Width = 12, Height = 1 }, null, new string('x', 2000)))
            .ToList();
        var document = new ReportDocument("", [], "", TimeZoneInfo.Utc, panels);
        Assert.NotEmpty(DashboardRenderer.RenderPng(document));
        Assert.NotEmpty(DashboardRenderer.RenderPdf(document, To));
    }

    // Groups matched but none has a number, as select avg(Elapsed) group by @Service where no Elapsed is one.
    [Fact]
    public void Panels_whose_values_are_all_none_still_draw()
    {
        var group = new ResultColumn("@Service", ColumnType.String, ColumnKind.Group);
        var time = new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group);
        var average = new ResultColumn("avg(Elapsed)", ColumnType.Number, ColumnKind.Aggregate);
        AggregateResult[] results =
        [
            new([average], [[null]], false),
            new([group, average], [["api", null], ["web", null]], false),
            new([time, average], [[From, null], [From.AddHours(1), null]], false),
            new([time, group, average], [[From, "api", null], [From.AddHours(1), "web", null]], false),
        ];
        foreach (var orientation in Enum.GetValues<BarOrientation>())
        {
            var panels = (from result in results
                          from v in Enum.GetValues<PanelVisualization>()
                          select new ReportPanel(
                              new DashboardPanel { Title = v.ToString(), Query = "", Visualization = v, Width = 3, Height = 1, Options = new PanelOptions { Orientation = orientation } },
                              new PanelResult(result, From, To, false, false),
                              null)).ToList();
            var document = new ReportDocument("", [], "", TimeZoneInfo.Utc, panels);
            Assert.NotEmpty(DashboardRenderer.RenderPng(document));
        }
    }

    // A query report's CSV (ReportRunner.AggregateCsv): an empty cell keeps its place, first in the line too.
    [Fact]
    public void An_aggregate_csv_keeps_empty_cells_in_place()
    {
        var result = new AggregateResult(
            [new ResultColumn("@Service", ColumnType.String, ColumnKind.Group), new ResultColumn("Region", ColumnType.String, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)],
            [[null, "eu", 540.0], ["api", null, 3.0], ["web", "us", null]],
            false);

        var csv = TellTail.Server.ReportRunner.AggregateCsv(result, 1_000_000, out var written);

        Assert.Equal(3, written);
        Assert.Equal("\"'@Service\",Region,count(*)\r\n,eu,540\r\napi,,3\r\nweb,us,\r\n", Encoding.UTF8.GetString(csv));
    }

    [GeneratedRegex(@"/Type /Page\b(?!s)")]
    private static partial Regex PageObject();

    [GeneratedRegex(@"/MediaBox \[0 0 ([0-9.]+) ([0-9.]+)\]")]
    private static partial Regex MediaBox();
}
