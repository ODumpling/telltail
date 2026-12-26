using System.Globalization;
using System.Text;
using System.Text.Json;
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

    private static ReportPanel Chart(string title, double[] values)
    {
        var result = new AggregateResult(
            [new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), new ResultColumn("sum(Bytes)", ColumnType.Number, ColumnKind.Aggregate)],
            [.. values.Select((v, i) => new object?[] { From.AddHours(i), v })],
            false);
        return new ReportPanel(
            new DashboardPanel { Title = title, Query = "", Visualization = PanelVisualization.Chart, Width = 6, Height = 2 },
            new PanelResult(result, From, From.AddHours(values.Length), false, false),
            null);
    }

    // The labels of a chart's value axis are written whole: they were cut on the left (the leading digits) past 80 units.
    [Theory]
    [InlineData(0, 180, "0 | 50 | 100 | 150 | 200")]
    [InlineData(0, 4e9, "0 | 1,000,000,000 | 2,000,000,000 | 3,000,000,000 | 4,000,000,000")]
    [InlineData(0, 4e11, "0 | 100B | 200B | 300B | 400B")]
    [InlineData(-4.1e13, 1e13, "-60T | -40T | -20T | 0 | 20T")]
    [InlineData(0, 9.9e17, "0 | 250,000T | 500,000T | 750,000T | 1,000,000T")]
    [InlineData(0, 4e30, "0 | 1E+30 | 2E+30 | 3E+30 | 4E+30")]
    [InlineData(0, 0.0004, "0 | 0.0001 | 0.0002 | 0.0003 | 0.0004")]
    [InlineData(0, 4e-13, "0 | 1E-13 | 2E-13 | 3E-13 | 4E-13")]
    [InlineData(0, 5e-324, "0 | 0.25 | 0.5 | 0.75 | 1")]
    [InlineData(0, 0, "0 | 0.25 | 0.5 | 0.75 | 1")]
    public void Axis_labels_fit_whatever_the_size_of_the_values(double min, double max, string expected)
    {
        var (low, high, step) = DashboardRenderer.NiceScale(min, max, 4);
        Assert.Equal(expected, string.Join(" | ", DashboardRenderer.AxisLabels(low, high, step, 74).Select(l => l.Text)));
    }

    [Fact]
    public void A_panel_that_cannot_be_drawn_says_so_and_the_others_are_drawn()
    {
        var document = new ReportDocument(
            "Dashboard", [], "", TimeZoneInfo.Utc, [Chart("Too wide", [-1.7e308, 1.7e308]), Chart("Tiny", [5e-324, 0]), Chart("Fine", [1, 2])]);
        var undrawn = new List<string>();

        var png = DashboardRenderer.RenderPng(document, (panel, _) => undrawn.Add(panel.Panel.Title));
        var pdf = DashboardRenderer.RenderPdf(document, To, (panel, _) => undrawn.Add(panel.Panel.Title));

        Assert.Equal(["Too wide", "Too wide"], undrawn);
        Assert.NotEmpty(pdf);
        using var image = SKBitmap.Decode(png);
        // The first panel's message, and the third's line.
        var scale = image.Width / DashboardRenderer.Width;
        bool Has(Func<SKColor, bool> color, int panel) =>
            (from x in Enumerable.Range(0, image.Width / 2)
             from y in Enumerable.Range((int)((120 + (panel / 2 * 368)) * scale), (int)(200 * scale))
             select image.GetPixel(x + (panel % 2 * (image.Width / 2)), y)).Any(color);
        Assert.True(Has(c => c.Red > 180 && c.Green < 80, panel: 0));
        Assert.False(Has(c => c.Red > 180 && c.Green < 80, panel: 2));
        Assert.True(Has(c => c.Blue > c.Red + 40, panel: 2));
    }

    // With fewer buckets than labels, the last one was centred on the plot's right edge and lost its right half.
    [Fact]
    public void The_last_time_label_is_not_cut()
    {
        using var image = SKBitmap.Decode(DashboardRenderer.RenderPng(new ReportDocument("Dashboard", [], "", TimeZoneInfo.Utc, [Chart("Few", [1, 1, 1])])));
        var scale = image.Width / DashboardRenderer.Width;

        // The row of time labels: the lowest with any ink above the panel's bottom border (its left edge is at the margin).
        var left = (int)(32 * scale) + 8;
        var right = (int)((32 + ((DashboardRenderer.Width - 64 - 16) / 2)) * scale) - 8;
        bool Ink(int x, int y) => image.GetPixel(x, y) is { Red: < 200 };
        var border = Enumerable.Range(0, image.Height).Last(y => Enumerable.Range(left, 40).All(x => image.GetPixel(x, y) != SKColors.White) && Enumerable.Range(left, right - left).All(x => image.GetPixel(x, y) != SKColors.White));
        var bottom = Enumerable.Range(0, border - 4).Last(y => Enumerable.Range(left, right - left).Any(x => Ink(x, y)));
        var last = Enumerable.Range(left, right - left).Last(x => Enumerable.Range(bottom - (int)(8 * scale), (int)(8 * scale)).Any(y => Ink(x, y)));

        // The panel's padding is 12 units, and the clip around its body 2 more: ink there is a label cut off.
        Assert.True(last < right + 8 - (int)(12 * scale), $"Ink to {last}, the body ends at {right + 8 - (12 * scale)}.");
    }

    [Fact]
    public void A_long_text_is_not_cut_inside_a_character()
    {
        var cut = DashboardRenderer.OneLine(new string('a', 499) + "😀" + new string('b', 100));
        Assert.Equal(new string('a', 499), cut);
        Assert.Equal(500, DashboardRenderer.OneLine(new string('a', 498) + "😀" + new string('b', 100)).Length);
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

    // Guarded as a formula would be, a negative number becomes text, which a spreadsheet's SUM leaves out without a word.
    [Fact]
    public void An_aggregate_csv_keeps_negative_numbers_as_numbers()
    {
        var result = new AggregateResult(
            [new ResultColumn("Offset", ColumnType.Number, ColumnKind.Group), new ResultColumn("Account", ColumnType.Json, ColumnKind.Group), new ResultColumn("sum(Delta)", ColumnType.Number, ColumnKind.Aggregate)],
            [[-5.0, Json("-12345678901234567890"), -1.5], [2.0, "-1+1", -1e20], [0.0, "x", double.NegativeInfinity]],
            false);

        var csv = TellTail.Server.ReportRunner.AggregateCsv(result, 1_000_000, out _);

        Assert.Equal(
            "Offset,Account,sum(Delta)\r\n-5,-12345678901234567890,-1.5\r\n2,\"'-1+1\",-100000000000000000000\r\n0,x,\"'-Infinity\"\r\n",
            Encoding.UTF8.GetString(csv));
    }

    // As the Events page exports it: an attribute's object with its characters as they are, its number as JavaScript has it.
    [Fact]
    public void An_aggregate_csv_writes_attributes_as_the_web_app_does()
    {
        var result = new AggregateResult(
            [new ResultColumn("Value", ColumnType.Json, ColumnKind.Group)],
            [[Json("""{"city":"Z\u00FCrich","size":[1,2.5]}""")], [Json("1.50")], [Json("\"R\\u0026D\"")], [Json("true")]],
            false);

        Assert.Equal(
            "Value\r\n\"{\"\"city\"\":\"\"Zürich\"\",\"\"size\"\":[1,2.5]}\"\r\n1.5\r\nR&D\r\ntrue\r\n",
            Encoding.UTF8.GetString(TellTail.Server.ReportRunner.AggregateCsv(result, 1_000_000, out _)));
    }

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    // An attribute's value arrives as JSON: its text is drawn as it is, not as JSON.
    [Theory]
    [InlineData("\"eu-west\"", "eu-west")]
    [InlineData("\"Z\\u00FCrich\"", "Zürich")]
    [InlineData("\"R\\u0026D <'+'>\"", "R&D <'+'>")]
    [InlineData("12.50", "12.5")]
    [InlineData("1e3", "1000")]
    [InlineData("12345678901234567890", "12345678901234567890")]
    [InlineData("true", "true")]
    [InlineData("null", "(none)")]
    [InlineData("{\"a\":\"Z\\u00FCrich\"}", "{\"a\":\"Zürich\"}")]
    [InlineData("{ \"\\uD83D\\uDE00\": [1.50, 12345678901234567890, \"a\\u00A0b\", null], \"b\": {} }", "{\"😀\":[1.5,12345678901234567890,\"a\u00A0b\",null],\"b\":{}}")]
    [InlineData("{\"9\":-0,\"b\":1,\"1\":2,\"01\":3,\"a\":-0.0}", "{\"1\":2,\"9\":0,\"b\":1,\"01\":3,\"a\":0}")]
    [InlineData("-0", "0")]
    [InlineData("[\"q\\\"\\\\\\n\\u0001\", true]", "[\"q\\\"\\\\\\n\\u0001\",true]")]
    public void An_attributes_value_is_labelled_as_in_the_web_app(string json, string expected)
    {
        Assert.Equal(expected, PanelData.FormatValue(Json(json)));

        var key = new ResultColumn("region", ColumnType.Json, ColumnKind.Group);
        var count = new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate);
        PanelResult Panel(params ResultColumn[] columns) =>
            new(new AggregateResult(columns, [columns.Length == 3 ? [From, Json(json), 2.0] : [Json(json), 2.0]], false), From, From.AddHours(1), false, false);
        var overTime = Panel(new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), key, count);
        Assert.Equal(expected, Assert.Single(PanelData.ToCategories(Panel(key, count), 10)!.Items).Label);
        Assert.Equal(expected, Assert.Single(PanelData.ToTimeSeries(overTime)!.Series).Label);
        Assert.Equal(expected, Assert.Single(PanelData.ToHeatmap(overTime, out _)!.Buckets));
    }

    [Fact]
    public void A_heatmap_orders_an_attributes_numbers_as_numbers()
    {
        var result = new AggregateResult(
            [new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), new ResultColumn("size", ColumnType.Json, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)],
            [.. new object?[] { Json("100"), Json("\"big\""), Json("5"), null, Json("20"), Json("10.5"), Json("-3") }.Select(size => new object?[] { From, size, 1.0 })],
            false);

        Assert.Equal(["-3", "5", "10.5", "20", "100", "big", "(none)"], PanelData.ToHeatmap(new PanelResult(result, From, From.AddHours(1), false, false), out _)!.Buckets);
    }

    // last(depth) of a number: with its unit and thresholds. An ID past 2^53 keeps its digits instead.
    [Theory]
    [InlineData("12345.678", 12345.678)]
    [InlineData("-5", -5.0)]
    [InlineData("9007199254740991", 9007199254740991.0)]
    [InlineData("9007199254740993", null)]
    [InlineData("1e300", 1e300)]
    [InlineData("\"12\"", null)]
    [InlineData("null", null)]
    public void An_attributes_number_is_shown_as_one(string json, double? expected) => Assert.Equal(expected, PanelData.ShownNumber(Json(json)));

    // Expected: what toLocaleString('en', { maximumFractionDigits: 3 }) gives in JavaScript (but for -0).
    [Theory]
    [InlineData(1766016000123457, "1,766,016,000,123,457")]
    [InlineData(1234567890123.456, "1,234,567,890,123.456")]
    [InlineData(-1234567890123456.75, "-1,234,567,890,123,456.8")]
    [InlineData(12345.6789, "12,345.679")]
    [InlineData(1.0005, "1.001")]
    [InlineData(0.0004, "0")]
    [InlineData(-0.0004, "0")]
    [InlineData(5e-324, "0")]
    [InlineData(0, "0")]
    [InlineData(1.2345678901234567e20, "123,456,789,012,345,670,000")]
    [InlineData(1.2345678901234567e30, "1,234,567,890,123,456,700,000,000,000,000")]
    public void Numbers_are_shown_with_all_their_digits(double value, string expected) => Assert.Equal(expected, PanelData.FormatNumber(value));

    // What doesn't fit a pie's legend or a panel's bars is counted: it was cut off, or written over.
    [Theory]
    [InlineData(5, false, 0, 100, 5, null)]
    [InlineData(5, true, 0, 100, 6, null)]
    [InlineData(10, false, 0, 100, 10, null)]
    [InlineData(10, false, 3, 100, 9, "4 more not shown")]
    [InlineData(25, false, 0, 100, 9, "16 more not shown")]
    [InlineData(25, true, 0, 100, 9, "16 more and Other not shown")]
    [InlineData(1, true, 0, 10, 1, "Other not shown")]
    [InlineData(2, false, 0, 5, 1, "1 more not shown")]
    [InlineData(5, false, 2000, 100, 5, "2,000 more not shown")]
    public void Categories_that_do_not_fit_are_counted(int count, bool other, int hidden, float height, int fitting, string? more)
    {
        var items = Enumerable.Range(0, count).Select(i => new Category($"c{i}", 1)).ToList();
        if (other)
        {
            items.Add(new Category("Other", 1, Other: true));
        }

        var data = new CategoryData(items, "count(*)", hidden);
        Assert.Equal(fitting, DashboardRenderer.Fitting(data, height, 10));
        Assert.Equal(more, DashboardRenderer.NotShown(data, fitting));
    }

    // A number cut short reads as another one: a long text gives way to it, and columns never go past the panel's edge.
    [Theory]
    [InlineData(new float[] { 100, 60 }, new float[] { 40, 60 }, 300, new float[] { 100, 60 })]
    [InlineData(new float[] { 2400, 60 }, new float[] { 40, 60 }, 300, new float[] { 240, 60 })]
    [InlineData(new float[] { 2400, 90, 60 }, new float[] { 40, 40, 60 }, 300, new float[] { 150, 90, 60 })]
    [InlineData(new float[] { 2400, 900, 60 }, new float[] { 40, 40, 60 }, 300, new float[] { 120, 120, 60 })]
    [InlineData(new float[] { 2400, 110, 110 }, new float[] { 40, 110, 110 }, 300, new float[] { 80, 110, 110 })]
    // Times, and numbers under long names: the names give way.
    [InlineData(new float[] { 120, 200, 200 }, new float[] { 120, 40, 40 }, 320, new float[] { 120, 100, 100 })]
    [InlineData(new float[] { 120, 200, 60 }, new float[] { 120, 40, 40 }, 280, new float[] { 120, 100, 60 })]
    // Too narrow for all.
    [InlineData(new float[] { 120, 200, 200 }, new float[] { 120, 40, 40 }, 180, new float[] { 120, 60 })]
    [InlineData(new float[] { 2400, 2400, 60 }, new float[] { 40, 40, 60 }, 90, new float[] { 45, 45 })]
    [InlineData(new float[] { 2400 }, new float[] { 40 }, 30, new float[] { 30 })]
    public void A_tables_columns_fit_its_panel_with_numbers_whole(float[] natural, float[] least, float available, float[] expected) =>
        Assert.Equal(expected, DashboardRenderer.ColumnWidths(natural, least, available));

    // Two panels alike but for the last digit of a number: drawn alike, that digit was cut.
    [Theory]
    [InlineData(PanelVisualization.Pie, 1, false)]
    [InlineData(PanelVisualization.Pie, 1, true)]
    [InlineData(PanelVisualization.Pie, 2, false)]
    [InlineData(PanelVisualization.Heatmap, 1, false)]
    [InlineData(PanelVisualization.Heatmap, 2, false)]
    [InlineData(PanelVisualization.Table, 2, false)]
    [InlineData(PanelVisualization.Table, 1, false)]
    [InlineData(PanelVisualization.Value, 1, false)]
    [InlineData(PanelVisualization.Value, 3, false)]
    [InlineData(PanelVisualization.Gauge, 1, false)]
    public void Numbers_are_whole_in_the_narrowest_panels(PanelVisualization visualization, int width, bool label)
    {
        byte[] Draw(string last)
        {
            var count = new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate);
            var number = double.Parse("123456" + (label ? "7" : last), CultureInfo.InvariantCulture);
            var result = visualization switch
            {
                PanelVisualization.Heatmap => new AggregateResult([new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), new ResultColumn("Size", ColumnType.Number, ColumnKind.Group), count], [[From, 100.0, number]], false),
                PanelVisualization.Table when width == 1 => new AggregateResult([new ResultColumn("Time", ColumnType.Time, ColumnKind.Group)], [[From.AddSeconds(number % 10)]], false),
                PanelVisualization.Value or PanelVisualization.Gauge => new AggregateResult([count], [[1_234_567_000 + (number % 10)]], false),
                PanelVisualization.Table => new AggregateResult(
                    [new ResultColumn("@Service", ColumnType.String, ColumnKind.Group), new ResultColumn("last(RequestId)", ColumnType.Json, ColumnKind.Aggregate)],
                    [["a-service-with-quite-a-long-name", Json("176601600012345" + last)]],
                    false),
                _ => new AggregateResult([new ResultColumn("Kind", ColumnType.String, ColumnKind.Group), count], [["v" + (label ? last : ""), number]], false),
            };
            var panel = new DashboardPanel { Title = "", Query = "", Visualization = visualization, Width = width, Height = 1 };
            return DashboardRenderer.RenderPng(new ReportDocument("", [], "", TimeZoneInfo.Utc, [new(panel, new PanelResult(result, From, To, false, false), null)]));
        }

        Assert.Equal(Draw("7"), Draw("7"));
        Assert.NotEqual(Draw("7"), Draw("8"));
    }

    [Fact]
    public void Values_above_narrow_bars_are_whole()
    {
        byte[] Draw(double value, int bars)
        {
            var columns = new[] { new ResultColumn("Kind", ColumnType.String, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate) };
            var rows = Enumerable.Range(0, bars).Select(i => new object?[] { $"v{i}", i == 0 ? 900_000.0 : value }).ToList();
            var panel = new DashboardPanel
            {
                Title = "",
                Query = "",
                Visualization = PanelVisualization.Bar,
                Width = 4,
                Height = 1,
                Options = new PanelOptions { Orientation = BarOrientation.Vertical },
            };
            return DashboardRenderer.RenderPng(new ReportDocument("", [], "", TimeZoneInfo.Utc, [new(panel, new PanelResult(new AggregateResult(columns, rows, false), From, To, false, false), null)]));
        }

        // The bars are as tall, to a pixel; only the value's last digits tell.
        Assert.NotEqual(Draw(734_567, 10), Draw(734_568, 10));
        Assert.Equal("734.57K", DashboardRenderer.Compact(734_567));
        Assert.Equal("-1.2B", DashboardRenderer.Compact(-1.2e9));
        Assert.Equal("999", DashboardRenderer.Compact(999));
        Assert.Equal("0", DashboardRenderer.Compact(0));
        Assert.Equal("0.5", DashboardRenderer.Compact(0.5));
        Assert.Equal("4E+17", DashboardRenderer.Compact(4e17));
    }

    private static byte[] DrawNarrow(PanelVisualization visualization, int width, object? value, object? group = null, PanelOptions? options = null)
    {
        var number = new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate);
        var result = group is null
            ? new AggregateResult([number], [[value]], false)
            : visualization == PanelVisualization.Heatmap
                ? new AggregateResult([new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), new ResultColumn("Key", ColumnType.Json, ColumnKind.Group), number], [[From, group, value]], false)
                : new AggregateResult([new ResultColumn("Key", ColumnType.String, ColumnKind.Group), number], [[group, value]], false);
        var panel = new DashboardPanel { Title = "", Query = "", Visualization = visualization, Width = width, Height = 1, Options = options };
        return DashboardRenderer.RenderPng(new ReportDocument("", [], "", TimeZoneInfo.Utc, [new(panel, new PanelResult(result, From, To, false, false), null)]));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void A_heatmaps_long_text_rows_are_labelled_cut_in_a_narrow_panel(int width)
    {
        const string Rest = "api/customers/{customerId}/orders/{orderId}/shipments/{shipmentId}/labels";
        Assert.NotEqual(DrawNarrow(PanelVisualization.Heatmap, width, 5.0, "/" + Rest), DrawNarrow(PanelVisualization.Heatmap, width, 5.0, "-" + Rest));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void A_single_attributes_long_id_is_whole(int width) =>
        Assert.NotEqual(
            DrawNarrow(PanelVisualization.Value, width, Json("7342589123456789501")), DrawNarrow(PanelVisualization.Value, width, Json("7342589123456789502")));

    [Fact]
    public void Values_beside_horizontal_bars_are_whole_in_the_narrowest_panel() =>
        Assert.NotEqual(DrawNarrow(PanelVisualization.Bar, 1, 1_234_567.0, "v"), DrawNarrow(PanelVisualization.Bar, 1, 1_234_567_000.0, "v"));

    [Fact]
    public void A_threshold_beside_a_value_is_whole()
    {
        byte[] Draw(double threshold) =>
            DrawNarrow(PanelVisualization.Value, 3, 1_234_567.0, options: new PanelOptions { Thresholds = [new PanelThreshold { Value = threshold, Color = "#ff0000" }] });
        Assert.NotEqual(Draw(1_000_000), Draw(1_000_001));
    }

    // A gauge one row high, however wide: its caption names what it shows besides the threshold reached.
    [Fact]
    public void A_gauges_caption_keeps_its_name_beside_a_threshold()
    {
        static byte[] Draw(string name)
        {
            var panel = new DashboardPanel
            {
                Title = "",
                Query = "",
                Visualization = PanelVisualization.Gauge,
                Width = 3,
                Height = 1,
                Options = new PanelOptions { Unit = "ms", Thresholds = [new PanelThreshold { Value = 1000, Color = "#ff0000" }] },
            };
            var result = new AggregateResult([new ResultColumn(name, ColumnType.Number, ColumnKind.Aggregate)], [[1234.0]], false);
            return DashboardRenderer.RenderPng(new ReportDocument("", [], "", TimeZoneInfo.Utc, [new(panel, new PanelResult(result, From, To, false, false), null)]));
        }

        Assert.NotEqual(Draw("count(*)"), Draw("count(x)"));
    }

    // Rows apart only in their last digits: their labels tell them apart.
    [Fact]
    public void A_heatmaps_rows_are_labelled_whole_in_a_narrow_panel()
    {
        byte[] Draw(double size) => DashboardRenderer.RenderPng(new ReportDocument("", [], "", TimeZoneInfo.Utc,
        [
            new(new DashboardPanel { Title = "", Query = "", Visualization = PanelVisualization.Heatmap, Width = 2, Height = 1 },
                new PanelResult(
                    new AggregateResult(
                        [new ResultColumn("time(1h)", ColumnType.Time, ColumnKind.Group), new ResultColumn("Size", ColumnType.Number, ColumnKind.Group), new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)],
                        [[From, size, 5.0]],
                        false),
                    From, To, false, false),
                null),
        ]));
        Assert.NotEqual(Draw(10_100), Draw(10_101));
    }

    [Fact]
    public void What_is_not_shown_is_said_briefly_in_a_narrow_panel()
    {
        CategoryData Data(bool other) => new([new Category("a", 1), new Category("b", 1), .. other ? [new Category("Other", 1, Other: true)] : Array.Empty<Category>()], "count(*)", 0);
        Assert.Equal("+1 more", DashboardRenderer.NotShown(Data(false), 1, brief: true));
        Assert.Equal("+1, Other", DashboardRenderer.NotShown(Data(true), 1, brief: true));
        Assert.Equal("+Other", DashboardRenderer.NotShown(Data(true), 2, brief: true));
        Assert.Null(DashboardRenderer.NotShown(Data(false), 2, brief: true));
    }

    // Expected: what String(value) gives in JavaScript.
    [Theory]
    [InlineData(0, "0")]
    [InlineData(12.5, "12.5")]
    [InlineData(1e15, "1000000000000000")]
    [InlineData(123456789012345680, "123456789012345680")]
    [InlineData(-1234567890123456.75, "-1234567890123456.8")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(1e21, "1e+21")]
    [InlineData(-1.5e300, "-1.5e+300")]
    [InlineData(0.0001, "0.0001")]
    [InlineData(0.00001, "0.00001")]
    [InlineData(-0.00000123, "-0.00000123")]
    [InlineData(1.23e-7, "1.23e-7")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(double.NaN, "NaN")]
    public void Numbers_read_as_in_the_web_app(double value, string expected) => Assert.Equal(expected, PanelData.Number(value));

    // As web/src/lib/api.ts hasOrderBy: a piped query's sort orders the result only after its last stats.
    [Theory]
    [InlineData("select count(*) group by time(1h), @Service order by count(*) desc", true)]
    [InlineData("select count(*) group by time(1h), @Service", false)]
    [InlineData("| stats count(*) by time(1h), @Service | sort count(*) desc", true)]
    [InlineData("| sort @Timestamp | eval x = 1", true)]
    [InlineData("| stats count(*) as n by @Service, time(1h) | sort n | stats max(n) by @Service, time(1d)", false)]
    [InlineData("| stats count(*) as n by @Service, time(1h) | sort n desc | limit 3 | stats sum(n) by time(1d) | sort sum(n)", true)]
    [InlineData("| stats count(*) by @Service | where @Service = '| sort x'", false)]
    // A joined query's stages are its own (#341, Opus r1).
    [InlineData("| join (| stats count(*) as n by a | sort n) on a", false)]
    [InlineData("| stats count(*) as n by a | join (| stats count(*) as all by a | sort all) on a | sort n", true)]
    public void A_sort_orders_the_result_after_the_last_stats(string query, bool ordered) => Assert.Equal(ordered, PanelData.HasOrderBy(query));

    // As web/src/lib/api.ts dropsGroups: a limit, or a where or join inner after stats, leaves groups out.
    [Theory]
    [InlineData("| stats count(*) by time(5m) | limit 10", true)]
    [InlineData("| stats count(*) by time(5m) | where count(*) > 1", true)]
    [InlineData("@Level = 1 | where a = 1 | stats count(*) by time(5m)", false)]
    [InlineData("| join (| stats count(*) as n by a | limit 3) on a | stats count(*) by time(5m)", false)]
    [InlineData("| join (| stats count(*) as n by a | where n > 1) on a | stats count(*) by time(5m)", false)]
    [InlineData("| stats count(*) by time(5m), a | join (| stats count(*) as n by a) on a", false)]
    [InlineData("| stats count(*) by time(5m), a | join inner (| stats count(*) as n by a) on a", true)]
    [InlineData("| join inner (| stats count(*) as n by a) on a | stats count(*) by time(5m)", false)]
    public void Groups_are_left_out_by_a_limit_or_a_filter_after_stats(string query, bool drops) => Assert.Equal(drops, PanelData.DropsGroups(query));

    [GeneratedRegex(@"/Type /Page\b(?!s)")]
    private static partial Regex PageObject();

    [GeneratedRegex(@"/MediaBox \[0 0 ([0-9.]+) ([0-9.]+)\]")]
    private static partial Regex MediaBox();
}
