using System.Globalization;
using System.Text.Json;
using SkiaSharp;
using TellTail.Data.Dashboards;
using TellTail.Query;

namespace TellTail.Reports;

/// <summary>One panel of a report: the dashboard's panel and its result, or why it failed.</summary>
public sealed record ReportPanel(DashboardPanel Panel, PanelResult? Result, string? Error);

/// <summary>What a dashboard report draws.</summary>
/// <param name="Title">The dashboard's title.</param>
/// <param name="Lines">Lines under the title: the time range, the variables' values.</param>
/// <param name="Footer">The footer's text (when it was made).</param>
/// <param name="Zone">Where times are shown.</param>
public sealed record ReportDocument(string Title, IReadOnlyList<string> Lines, string Footer, TimeZoneInfo Zone, IReadOnlyList<ReportPanel> Panels);

/// <summary>A report too large to draw in the asked format.</summary>
public sealed class ReportTooLargeException(string message) : Exception(message);

/// <summary>
/// Draws a dashboard report with SkiaSharp, to a PNG (one image of the whole dashboard) or a PDF (A4 landscape pages,
/// breaking only between rows of panels). Panels are laid out as the dashboard places them on a wide screen: a
/// 12-column grid, rows 176 units high, each panel spanning its width and height, placed in order where it first fits
/// (CSS grid's auto-placement). Each draws its visualization as the web app does (<see cref="PanelData"/>): charts,
/// tables, single values, pies, bars, heatmaps and gauges; a map is listed as a table of its places, and anything that
/// doesn't fit its visualization is a table with the dashboard's note. Charts aren't interactive and show at most
/// <see cref="PanelData.MaxSeries"/> lines; tables show the rows that fit.
/// </summary>
public static class DashboardRenderer
{
    public const float Width = 1200;
    private const float Margin = 32;
    private const float Gap = 16;
    private const float RowHeight = 176;
    private const float Padding = 12;
    private const float TitleSize = 13;

    // PNG: twice the units across (sharp on high-density screens) while that stays within MaxPngPixels, else once.
    private const int MaxPngPixels = 40_000_000;

    // PDF: A4 landscape, in points; the content is scaled to fit its width.
    private const float PageWidth = 842;
    private const float PageHeight = 595;
    private const float PdfScale = PageWidth / Width;

    private static readonly SKColor Foreground = SKColor.Parse("#252525");
    private static readonly SKColor Muted = SKColor.Parse("#737373");
    private static readonly SKColor Border = SKColor.Parse("#e5e5e5");
    private static readonly SKColor Track = SKColor.Parse("#f0f0f0");
    private static readonly SKColor Destructive = SKColor.Parse("#dc2626");
    private static readonly SKColor Background = SKColors.White;

    /// <summary>The theme's series palette (light), in its fixed order; then gray.</summary>
    public static readonly SKColor[] Palette =
        [.. new[] { "#257de0", "#f47230", "#00b894", "#f2a600", "#ee7fac", "#008a17", "#6a4ce2", "#ec4647" }.Select(SKColor.Parse)];

    private static readonly Dictionary<string, SKColor> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["blue"] = Palette[0],
        ["orange"] = Palette[1],
        ["teal"] = Palette[2],
        ["yellow"] = Palette[3],
        ["pink"] = Palette[4],
        ["green"] = Palette[5],
        ["purple"] = Palette[6],
        ["red"] = Palette[7],
        ["gray"] = Muted,
    };

    /// <summary>A panel colour (palette name or <c>#rrggbb</c>); unknown ones are <paramref name="fallback"/>.</summary>
    public static SKColor Color(string? color, SKColor fallback)
    {
        if (string.IsNullOrEmpty(color))
        {
            return fallback;
        }

        if (Named.TryGetValue(color, out var named))
        {
            return named;
        }

        return PanelColors.Normalize(color) is { } hex && hex.StartsWith('#') ? SKColor.Parse(hex) : fallback;
    }

    /// <summary>
    /// Series <paramref name="index"/>'s colour: the panel's chosen one, else the palette's; a palette colour taken by a
    /// chosen series is swapped for one the chosen series left free (as the web app does).
    /// </summary>
    public static SKColor SeriesColor(PanelOptions? options, int index)
    {
        var chosen = options?.Colors ?? [];
        var own = Palette[index % Palette.Length];
        if (index < chosen.Count)
        {
            return Color(chosen[index], own);
        }

        var taken = chosen.Select(c => Color(c, SKColors.Transparent)).ToList();
        if (!taken.Contains(own))
        {
            return own;
        }

        var free = Palette.Take(chosen.Count).Where(c => !taken.Contains(c)).ToList();
        var repeats = Palette.Where((c, i) => i >= chosen.Count && taken.Contains(c)).ToList();
        var at = repeats.IndexOf(own);
        return at >= 0 && at < free.Count ? free[at] : own;
    }

    /// <summary>Where each panel goes (grid columns and rows), in order: CSS grid's sparse auto-placement over 12 columns.</summary>
    public static IReadOnlyList<(int Column, int Row, int Width, int Height)> Place(IEnumerable<DashboardPanel> panels)
    {
        var placed = new List<(int, int, int, int)>();
        var taken = new List<bool[]>();
        int cursorRow = 0, cursorColumn = 0;
        foreach (var panel in panels)
        {
            var width = Math.Clamp(panel.Width, 1, DashboardPanel.Columns);
            var height = Math.Clamp(panel.Height, 1, DashboardPanel.MaxHeight);
            int row = cursorRow, column = cursorColumn;
            while (true)
            {
                if (column + width > DashboardPanel.Columns)
                {
                    row++;
                    column = 0;
                    continue;
                }

                if (Free(row, column, width, height))
                {
                    break;
                }

                column++;
            }

            for (var r = row; r < row + height; r++)
            {
                while (taken.Count <= r)
                {
                    taken.Add(new bool[DashboardPanel.Columns]);
                }

                for (var c = column; c < column + width; c++)
                {
                    taken[r][c] = true;
                }
            }

            placed.Add((column, row, width, height));
            cursorRow = row;
            cursorColumn = column + width;
        }

        return placed;

        bool Free(int row, int column, int width, int height)
        {
            for (var r = row; r < row + height && r < taken.Count; r++)
            {
                for (var c = column; c < column + width; c++)
                {
                    if (taken[r][c])
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    private sealed record Layout(float HeaderHeight, IReadOnlyList<SKRect> Rects, float Height);

    private static Layout Measure(ReportDocument document)
    {
        var header = Margin + 30 + (document.Lines.Count * 20) + 12;
        var columnWidth = (Width - (2 * Margin) - (Gap * (DashboardPanel.Columns - 1))) / DashboardPanel.Columns;
        var places = Place(document.Panels.Select(p => p.Panel));
        var rects = places.Select(p => SKRect.Create(
            Margin + (p.Column * (columnWidth + Gap)),
            header + (p.Row * (RowHeight + Gap)),
            (p.Width * columnWidth) + ((p.Width - 1) * Gap),
            (p.Height * RowHeight) + ((p.Height - 1) * Gap))).ToList();
        var bottom = rects.Count == 0 ? header + 40 : rects.Max(r => r.Bottom);
        return new Layout(header, rects, bottom + 40 + Margin);
    }

    /// <summary>The report as one PNG image. A panel that can't be drawn says so in its place, and is given to <paramref name="undrawn"/>.</summary>
    /// <exception cref="ReportTooLargeException">The dashboard is too tall for an image (use a PDF).</exception>
    public static byte[] RenderPng(ReportDocument document, Action<ReportPanel, Exception>? undrawn = null)
    {
        var layout = Measure(document);
        var scale = Width * 2 * layout.Height * 2 <= MaxPngPixels ? 2f : 1f;
        if (Width * scale * layout.Height * scale > MaxPngPixels)
        {
            throw new ReportTooLargeException($"The dashboard is too tall for a PNG image ({layout.Height:0} units); send it as a PDF.");
        }

        var info = new SKImageInfo((int)Math.Ceiling(Width * scale), (int)Math.Ceiling(layout.Height * scale), SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info) ?? throw new ReportTooLargeException("Couldn't allocate the image.");
        var canvas = surface.Canvas;
        canvas.Clear(Background);
        canvas.Scale(scale);
        DrawHeader(canvas, document);
        for (var i = 0; i < document.Panels.Count; i++)
        {
            DrawPanel(canvas, layout.Rects[i], document.Panels[i], document.Zone, undrawn);
        }

        DrawFooter(canvas, document.Footer, layout.Height - Margin - 12, null);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// The report as a PDF: A4 landscape pages (a longer one where one band of rows is taller than a page). A panel that
    /// can't be drawn says so in its place, and is given to <paramref name="undrawn"/>.
    /// </summary>
    public static byte[] RenderPdf(ReportDocument document, DateTimeOffset createdAt, Action<ReportPanel, Exception>? undrawn = null)
    {
        var layout = Measure(document);

        // Bands of grid rows no panel crosses: a page breaks only between them.
        var bands = new List<(float Top, float Bottom, List<int> Panels)>();
        foreach (var i in Enumerable.Range(0, layout.Rects.Count).OrderBy(i => layout.Rects[i].Top))
        {
            var rect = layout.Rects[i];
            if (bands.Count > 0 && rect.Top < bands[^1].Bottom)
            {
                var band = bands[^1];
                band.Panels.Add(i);
                bands[^1] = (band.Top, Math.Max(band.Bottom, rect.Bottom), band.Panels);
            }
            else
            {
                bands.Add((rect.Top, rect.Bottom, [i]));
            }
        }

        var pageUnits = PageHeight / PdfScale;
        // The first page starts at the top (the header); a band that doesn't fit on the page starts the next one.
        var pages = new List<(float Top, float Bottom, List<int> Panels)>();
        foreach (var band in bands)
        {
            if (pages.Count == 0)
            {
                pages.Add((0, band.Bottom, [.. band.Panels]));
            }
            else if (band.Bottom - pages[^1].Top + Margin + 40 <= pageUnits)
            {
                var page = pages[^1];
                page.Panels.AddRange(band.Panels);
                pages[^1] = (page.Top, band.Bottom, page.Panels);
            }
            else
            {
                pages.Add((band.Top - Margin, band.Bottom, [.. band.Panels]));
            }
        }

        if (pages.Count == 0)
        {
            pages.Add((0, layout.HeaderHeight, []));
        }

        using var stream = new MemoryStream();
        using (var pdf = SKDocument.CreatePdf(stream, new SKDocumentPdfMetadata
        {
            Title = document.Title,
            Creator = "TellTail",
            Producer = "TellTail",
            Creation = createdAt.UtcDateTime,
            Modified = createdAt.UtcDateTime,
            RasterDpi = 144,
        }))
        {
            for (var p = 0; p < pages.Count; p++)
            {
                var (top, bottom, panels) = pages[p];
                var units = Math.Max(pageUnits, bottom - top + Margin + 40);
                var canvas = pdf.BeginPage(PageWidth, units * PdfScale);
                canvas.Scale(PdfScale);
                canvas.Translate(0, -top);
                if (p == 0)
                {
                    DrawHeader(canvas, document);
                }

                foreach (var i in panels)
                {
                    DrawPanel(canvas, layout.Rects[i], document.Panels[i], document.Zone, undrawn);
                }

                DrawFooter(canvas, document.Footer, top + units - Margin, pages.Count > 1
                    ? string.Create(CultureInfo.InvariantCulture, $"Page {p + 1} of {pages.Count}")
                    : null);
                pdf.EndPage();
            }

            pdf.Close();
        }

        return stream.ToArray();
    }

    // ---- Text

    private static SKPaint Fill(SKColor color) => new() { Color = color, IsAntialias = true, Style = SKPaintStyle.Fill };

    private static SKPaint Stroke(SKColor color, float width) =>
        new() { Color = color, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };

    /// <summary>Draws one line of text (cut with … to <paramref name="maxWidth"/>), its baseline at <paramref name="y"/>; returns its width.</summary>
    private static float Text(
        SKCanvas canvas, string text, float x, float y, float size, SKColor color, bool bold = false, SKTextAlign align = SKTextAlign.Left, float maxWidth = float.MaxValue)
    {
        text = OneLine(text);
        using var font = ReportFonts.For(text, size, bold);
        text = Fit(text, font, maxWidth);
        using var paint = Fill(color);
        canvas.DrawText(text, x, y, align, font, paint);
        return font.MeasureText(text);
    }

    // Smaller where there isn't room for it, so it is whole: a number cut short reads as another one. Under 5 units it
    // can't be read, and isn't drawn.
    private static void WholeText(
        SKCanvas canvas, string text, float x, float y, float size, SKColor color, float maxWidth, bool bold = false, SKTextAlign align = SKTextAlign.Left)
    {
        size = WholeSize(text, size, maxWidth, bold);
        if (size >= MinWholeSize)
        {
            Text(canvas, text, x, y, size, color, bold, align);
        }
    }

    private const float MinWholeSize = 5;

    // The size at which text is at most maxWidth wide: size, or smaller.
    private static float WholeSize(string text, float size, float maxWidth, bool bold = false) =>
        Math.Min(size, size * maxWidth / Math.Max(1, MeasureText(text, size, bold)));

    private static float MeasureText(string text, float size, bool bold = false)
    {
        text = OneLine(text);
        using var font = ReportFonts.For(text, size, bold);
        return font.MeasureText(text);
    }

    /// <summary>The text on one line, at most 500 characters of it (a cut never splits a surrogate pair: half of one draws nothing at all).</summary>
    internal static string OneLine(string text) =>
        (text.Length > 500 ? text[..(char.IsHighSurrogate(text[499]) ? 499 : 500)] : text).ReplaceLineEndings(" ").Replace('\t', ' ');

    private static string Fit(string text, SKFont font, float maxWidth)
    {
        if (maxWidth <= 0)
        {
            return "";
        }

        if (font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        var ellipsis = font.MeasureText("…");
        var count = (int)font.BreakText(text, Math.Max(0, maxWidth - ellipsis));

        // Don't split a surrogate pair.
        if (count > 0 && count < text.Length && char.IsHighSurrogate(text[count - 1]))
        {
            count--;
        }

        return count <= 0 ? "…" : text[..count].TrimEnd() + "…";
    }

    /// <summary>Words wrapped to <paramref name="maxWidth"/>, at most <paramref name="maxLines"/> lines (the last cut with …).</summary>
    private static List<string> Wrap(string text, float size, float maxWidth, int maxLines)
    {
        using var font = ReportFonts.For(text, size, false);
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.ReplaceLineEndings(" ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = line.Length == 0 ? word : line + " " + word;
            if (font.MeasureText(next) <= maxWidth || line.Length == 0)
            {
                line = next;
                continue;
            }

            lines.Add(line);
            line = word;
            if (lines.Count == maxLines)
            {
                break;
            }
        }

        if (lines.Count < maxLines && line.Length > 0)
        {
            lines.Add(line);
        }
        else if (lines.Count == maxLines && line.Length > 0)
        {
            lines[^1] += " " + line;
        }

        return [.. lines.Select((l, i) => i == lines.Count - 1 || font.MeasureText(l) > maxWidth ? Fit(l, font, maxWidth) : l)];
    }

    // ---- Page parts

    private static void DrawHeader(SKCanvas canvas, ReportDocument document)
    {
        var y = Margin + 22;
        Text(canvas, document.Title, Margin, y, 22, Foreground, bold: true, maxWidth: Width - (2 * Margin) - 120);
        Text(canvas, "TellTail", Width - Margin, y, 12, Muted, bold: true, align: SKTextAlign.Right);
        y += 8;
        foreach (var line in document.Lines)
        {
            y += 20;
            Text(canvas, line, Margin, y, 13, Muted, maxWidth: Width - (2 * Margin));
        }
    }

    private static void DrawFooter(SKCanvas canvas, string footer, float y, string? page)
    {
        Text(canvas, footer, Margin, y, 11, Muted, maxWidth: Width - (2 * Margin) - 100);
        if (page is not null)
        {
            Text(canvas, page, Width - Margin, y, 11, Muted, align: SKTextAlign.Right);
        }
    }

    private static void DrawPanel(SKCanvas canvas, SKRect rect, ReportPanel panel, TimeZoneInfo zone, Action<ReportPanel, Exception>? undrawn)
    {
        using (var border = Stroke(Border, 1))
        {
            canvas.DrawRoundRect(rect, 6, 6, border);
        }

        Text(canvas, panel.Panel.Title, rect.Left + Padding, rect.Top + Padding + TitleSize, TitleSize, Foreground, bold: true, maxWidth: rect.Width - (2 * Padding));
        var body = new SKRect(rect.Left + Padding, rect.Top + Padding + TitleSize + 10, rect.Right - Padding, rect.Bottom - Padding);
        var clip = new SKRect(body.Left - 2, body.Top - 2, body.Right + 2, body.Bottom + 2);
        var saved = canvas.Save();
        canvas.ClipRect(clip);
        try
        {
            if (panel.Error is { } error)
            {
                Message(canvas, body, error, Destructive);
            }
            else if (panel.Result is { } result)
            {
                DrawBody(canvas, body, panel.Panel, result, zone);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // One panel's data mustn't cost the report its other panels: say so over whatever was drawn of it.
            undrawn?.Invoke(panel, ex);
            canvas.RestoreToCount(saved);
            canvas.Save();
            canvas.ClipRect(clip);
            using (var blank = Fill(Background))
            {
                canvas.DrawRect(clip, blank);
            }

            Message(canvas, body, "This panel couldn't be drawn.", Destructive);
        }
        finally
        {
            canvas.RestoreToCount(saved);
        }
    }

    private static void Message(SKCanvas canvas, SKRect body, string text, SKColor color)
    {
        var y = body.Top + 12;
        foreach (var line in Wrap(text, 12, body.Width, Math.Max(1, (int)(body.Height / 16))))
        {
            Text(canvas, line, body.Left, y, 12, color, maxWidth: body.Width);
            y += 16;
        }
    }

    private static void DrawBody(SKCanvas canvas, SKRect body, DashboardPanel panel, PanelResult result, TimeZoneInfo zone)
    {
        var visualization = VisualizationName(panel.Visualization);
        switch (panel.Visualization)
        {
            case PanelVisualization.Value or PanelVisualization.Gauge:
                {
                    var number = PanelData.SingleNumber(result.Result);
                    if (panel.Visualization == PanelVisualization.Gauge && number is { } gauge)
                    {
                        DrawGauge(canvas, body, gauge.Value, gauge.Name, panel.Options);
                        return;
                    }

                    var index = Enumerable.Range(0, result.Result.Columns.Count).FirstOrDefault(i => result.Result.Columns[i].Kind == ColumnKind.Aggregate, -1);
                    var value = index >= 0 && result.Result.Rows.Count > 0 ? result.Result.Rows[0][index] : null;
                    if (panel.Visualization == PanelVisualization.Gauge)
                    {
                        Text(canvas, "A gauge needs a number aggregate (select avg(Elapsed)); showing the value.", body.Left, body.Top + 10, 11, Muted, maxWidth: body.Width);
                        body.Top += 16;
                    }

                    DrawValue(canvas, body, value, index >= 0 ? result.Result.Columns[index].Name : null, result.Result.Rows.Count, panel.Options);
                    return;
                }

            case PanelVisualization.Chart when PanelData.ToTimeSeries(result) is { } series:
                DrawChart(canvas, body, series, panel.Options, zone);
                return;

            case PanelVisualization.Pie or PanelVisualization.Bar:
                {
                    var limit = panel.Options?.Limit ?? (panel.Visualization == PanelVisualization.Pie ? PanelData.DefaultPieLimit : PanelData.DefaultBarLimit);
                    if (PanelData.ToCategories(result, limit) is { } categories
                        && (panel.Visualization == PanelVisualization.Bar || categories.Items.Any(c => c.Value > 0)))
                    {
                        if (panel.Visualization == PanelVisualization.Pie)
                        {
                            DrawPie(canvas, body, categories, panel.Options);
                        }
                        else
                        {
                            DrawBars(canvas, body, categories, panel.Options);
                        }

                        return;
                    }

                    break;
                }

            case PanelVisualization.Heatmap:
                {
                    if (PanelData.ToHeatmap(result, out var tooLarge) is { } heatmap)
                    {
                        DrawHeatmap(canvas, body, heatmap, panel.Options, zone);
                        return;
                    }

                    DrawTable(canvas, body, result, zone, PanelData.FallbackNote(visualization, result, tooLarge));
                    return;
                }
        }

        var note = panel.Visualization == PanelVisualization.Table ? "" : PanelData.FallbackNote(visualization, result, false);
        DrawTable(canvas, body, result, zone, note);
    }

    private static string VisualizationName(PanelVisualization visualization) => visualization.ToString().ToLowerInvariant();

    // ---- Visualizations

    private static void DrawValue(SKCanvas canvas, SKRect body, object? value, string? name, int rows, PanelOptions? options)
    {
        var number = PanelData.ShownNumber(value);
        var step = number is { } n ? ThresholdFor(n, options?.Thresholds) : null;
        var shown = number is { } v ? PanelData.FormatNumber(v, options?.Unit) : value is null ? "—" : PanelData.FormatValue(value);
        var size = Math.Clamp(body.Height * 0.32f, 16, 44);
        var left = body.Left;
        var middle = body.MidY + (name is null ? size * 0.35f : 0);
        if (step is not null)
        {
            using var bar = Fill(Color(step.Color, Palette[0]));
            canvas.DrawRect(SKRect.Create(body.Left, middle - size, 4, size + 22), bar);
            left += 14;
        }

        if (PanelData.IsWhole(value) || number is not null)
        {
            // Drawn small rather than not at all (an ID of 19 digits fits the narrowest panel at 4).
            size = Math.Max(4, WholeSize(shown, size, body.Right - left, bold: true));
        }

        var width = Text(canvas, shown, left, middle, size, Foreground, bold: true, maxWidth: body.Right - left + 0.1f);
        var label = name is not null && rows > 1 ? $"{name} (first of {rows.ToString("N0", CultureInfo.InvariantCulture)} rows)" : name;
        var below = left;
        if (step is not null)
        {
            // The threshold reached, beside the value, or under it where it doesn't fit there whole.
            var reached = "≥ " + PanelData.FormatNumber(step.Value, options?.Unit);
            if (left + width + 8 + MeasureText(reached, 11) <= body.Right)
            {
                Text(canvas, reached, left + width + 8, middle, 11, Muted);
            }
            else
            {
                WholeText(canvas, reached, left, middle + 20, 11, Muted, body.Right - left);
                below += MeasureText(reached, 11) + 8;
            }
        }

        if (label is not null && body.Right - below >= 20)
        {
            Text(canvas, label, below, middle + 20, 11, Muted, maxWidth: body.Right - below);
        }
    }

    private static PanelThreshold? ThresholdFor(double value, IEnumerable<PanelThreshold>? thresholds)
    {
        PanelThreshold? found = null;
        foreach (var t in thresholds ?? [])
        {
            if (value >= t.Value)
            {
                found = t;
            }
        }

        return found;
    }

    private static void DrawGauge(SKCanvas canvas, SKRect body, double? value, string name, PanelOptions? options)
    {
        var thresholds = options?.Thresholds ?? [];
        var (min, max) = PanelData.GaugeScale(value, options?.Min, options?.Max, thresholds.Count > 0 ? thresholds[^1].Value : null);
        var baseColor = Color(options?.Colors.FirstOrDefault(), Palette[0]);
        var step = value is { } v ? ThresholdFor(v, thresholds) : null;
        var color = step is null ? baseColor : Color(step.Color, baseColor);

        // A half circle, with the value and the scale's labels under it (as the web app draws it), the whole centred.
        var size = Math.Clamp(body.Height * 0.16f, 12, 26);
        var below = size + 24;
        var reached = step is null ? null : $"≥ {PanelData.FormatNumber(step.Value, options?.Unit)}";
        var caption = reached is null ? name : $"{name} · {reached}";
        var ends = Math.Max(MeasureText(PanelData.FormatNumber(min), 10), MeasureText(PanelData.FormatNumber(max), 10)) + 8;
        float Radius() => Math.Max(12, Math.Min(body.Width * 0.36f, (body.Height - below - 12) / 1.25f));
        float Room(float r) => (2.2f * r) - (2 * ends);

        // A threshold's caption that doesn't fit between the scale's ends gets a line of its own.
        var apart = reached is not null && MeasureText(caption, 10) > Room(Radius());
        below += apart ? 13 : 0;
        var radius = Radius();
        var center = new SKPoint(body.MidX, body.Top + ((body.Height - (radius * 1.25f) - below) / 2) + (radius * 1.25f));
        var track = radius * 0.2f;
        var oval = new SKRect(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius);
        float Angle(double at) => 180f + (180f * (float)Math.Clamp((at - min) / (max - min), 0, 1));

        using (var paint = Stroke(Track, track))
        {
            paint.StrokeCap = SKStrokeCap.Butt;
            canvas.DrawArc(oval, 180, 180, false, paint);
        }

        var bands = thresholds.Where(t => t.Value < max).ToList();
        if (bands.Count > 0)
        {
            var outer = new SKRect(oval.Left - track * 0.9f, oval.Top - track * 0.9f, oval.Right + track * 0.9f, oval.Bottom + track * 0.9f);
            var stops = new List<(double Value, SKColor Color)> { (min, baseColor) };
            stops.AddRange(bands.Select(t => (Math.Max(min, t.Value), Color(t.Color, baseColor))));
            for (var i = 0; i < stops.Count; i++)
            {
                var from = Angle(stops[i].Value);
                var to = Angle(i + 1 < stops.Count ? stops[i + 1].Value : max);
                if (to <= from)
                {
                    continue;
                }

                using var paint = Stroke(stops[i].Color, Math.Max(2, track * 0.25f));
                paint.StrokeCap = SKStrokeCap.Butt;
                canvas.DrawArc(outer, from, to - from, false, paint);
            }
        }

        if (value is { } current && current > min)
        {
            using var paint = Stroke(color, track);
            paint.StrokeCap = SKStrokeCap.Butt;
            canvas.DrawArc(oval, 180, Angle(current) - 180, false, paint);
        }

        var text = value is { } shown ? PanelData.FormatNumber(shown, options?.Unit) : "—";
        var valueY = center.Y + size + 2;
        WholeText(canvas, text, center.X, valueY, size, Foreground, body.Width, bold: true, align: SKTextAlign.Center);
        var labelY = valueY + 16;
        var half = radius + (track / 2);
        WholeText(canvas, PanelData.FormatNumber(min), center.X - half, labelY, 10, Muted, half - 3);
        WholeText(canvas, PanelData.FormatNumber(max), center.X + half, labelY, 10, Muted, half - 3, align: SKTextAlign.Right);
        if (apart)
        {
            // Both, if need be smaller; without room for that, the threshold alone, whole.
            WholeText(canvas, WholeSize(caption, 10, body.Width) >= 7 ? caption : reached!, center.X, labelY + 13, 10, Muted, body.Width, align: SKTextAlign.Center);
        }
        else if (Room(radius) >= 20)
        {
            Text(canvas, caption, center.X, labelY, 10, Muted, align: SKTextAlign.Center, maxWidth: Room(radius));
        }
    }

    private static string TimeLabel(DateTimeOffset time, TimeSpan span, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(time, zone);
        var format = span <= TimeSpan.FromDays(2) ? "HH:mm" : span <= TimeSpan.FromDays(60) ? "MMM d" : "MMM yyyy";
        return local.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Draws labels under a plot for some of its <paramref name="times"/>, evenly spread, each at
    /// <paramref name="x"/> of its index: the first starts there and the last ends there, so neither leaves the plot. Only the first where there
    /// isn't room for two.
    /// </summary>
    private static void DrawTimeLabels(SKCanvas canvas, DateTimeOffset[] times, float width, Func<int, float> x, float y, TimeZoneInfo zone)
    {
        var last = times.Length - 1;
        var span = times[last] - times[0];
        var ticks = Math.Clamp((int)(width / 110), 1, 8);
        if (ticks == 1 && MeasureText(TimeLabel(times[0], span, zone), 10) + MeasureText(TimeLabel(times[last], span, zone), 10) + 6 > width)
        {
            Text(canvas, TimeLabel(times[0], span, zone), x(0), y, 10, Muted, maxWidth: width);
            return;
        }

        foreach (var index in Enumerable.Range(0, ticks + 1).Select(i => (int)Math.Round((double)i / ticks * last)).Distinct())
        {
            var align = last == 0 ? SKTextAlign.Center : index == 0 ? SKTextAlign.Left : index == last ? SKTextAlign.Right : SKTextAlign.Center;
            Text(canvas, TimeLabel(times[index], span, zone), x(index), y, 10, Muted, align: align);
        }
    }

    /// <summary>About <paramref name="count"/> round steps from <paramref name="min"/> to <paramref name="max"/>.</summary>
    internal static (double Min, double Max, double Step) NiceScale(double min, double max, int count)
    {
        // Nothing to spread (or numbers too close to zero to divide): one step.
        if (max - min < 1e-300)
        {
            max = min + 1;
        }

        var rough = (max / count) - (min / count);
        var power = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        var step = new[] { 1, 2, 2.5, 5 }.Select(s => s * power).FirstOrDefault(s => s >= rough, 10 * power);
        var (low, high) = (Math.Floor(min / step) * step, Math.Ceiling(max / step) * step);

        // Near the largest numbers, rounding outwards (or the distance itself) is past what a number can be.
        return double.IsFinite(high - low) ? (low, high, step) : throw new ArithmeticException($"A scale from {min:R} to {max:R} is too wide to draw.");
    }

    /// <summary>The labels of a scale's steps, from <paramref name="low"/> up, all written alike and none wider than <paramref name="maxWidth"/> where that can be.</summary>
    internal static List<(double Value, string Text)> AxisLabels(double low, double high, double step, float maxWidth)
    {
        var values = new List<double>();
        for (var i = 0; low + (i * step) <= high + (step / 2); i++)
        {
            var value = low + (i * step);
            values.Add(Math.Abs(value) < step / 2 ? 0 : value);
        }

        // In full (with the decimals the step has: up to two digits, 0.25) where that fits, else in thousands, millions, …,
        // else as powers of ten.
        var most = Math.Max(Math.Abs(low), Math.Abs(high));
        var decimals = Math.Max(0, 1 - (int)Math.Floor(Math.Log10(step)));
        var (unit, suffix) = most >= 1e12 ? (1e12, "T") : most >= 1e9 ? (1e9, "B") : most >= 1e6 ? (1e6, "M") : (1e3, "K");
        var full = Written(1, $"#,##0.{new string('#', Math.Min(decimals, 12))}");
        if (most < 1e15 && decimals <= 12 && Fits(full))
        {
            return full;
        }

        var compact = Written(unit, $"#,##0.##{suffix}");
        return most >= 1e3 && Fits(compact) ? compact : Written(1, "0.##E+0");

        List<(double Value, string Text)> Written(double divisor, string format) =>
            [.. values.Select(v => (v, v == 0 ? "0" : (v / divisor).ToString(format, CultureInfo.InvariantCulture)))];

        bool Fits(List<(double Value, string Text)> labels) => labels.Max(l => MeasureText(l.Text, 10)) <= maxWidth;
    }

    private static void DrawChart(SKCanvas canvas, SKRect body, TimeSeriesData data, PanelOptions? options, TimeZoneInfo zone)
    {
        var values = data.Series.SelectMany(s => s.Values).Where(v => v is not null).Select(v => v!.Value).ToList();
        if (values.Count == 0 || data.Times.Length == 0)
        {
            Text(canvas, "No data in this time range.", body.MidX, body.MidY, 12, Muted, align: SKTextAlign.Center);
            return;
        }

        // Legend: one line of swatches and labels at the bottom (as many as fit, then how many more).
        var legendHeight = data.Series.Count > 1 || data.Hidden > 0 ? 18f : 0;
        var (low, high, step) = NiceScale(Math.Min(0, values.Min()), Math.Max(0, values.Max()), 4);
        const float MaxLabel = 74;
        var labels = AxisLabels(low, high, step, MaxLabel);
        var axis = labels.Max(l => MeasureText(l.Text, 10)) + 6;
        var plot = new SKRect(body.Left + axis, body.Top + 4, body.Right - 4, body.Bottom - legendHeight - 18);
        if (plot.Height < 10 || plot.Width < 10)
        {
            return;
        }

        float Y(double v) => plot.Bottom - (float)((v - low) / (high - low) * plot.Height);
        var t0 = data.Times[0].UtcTicks;
        var t1 = data.Times[^1].UtcTicks;
        float X(DateTimeOffset t) => t1 == t0 ? plot.MidX : plot.Left + (float)((double)(t.UtcTicks - t0) / (t1 - t0) * plot.Width);

        using (var grid = Stroke(Border, 1))
        {
            foreach (var (value, text) in labels)
            {
                var y = Y(value);
                canvas.DrawLine(plot.Left, y, plot.Right, y, grid);
                Text(canvas, text, plot.Left - 6, y + 3.5f, 10, Muted, align: SKTextAlign.Right);
            }
        }

        DrawTimeLabels(canvas, data.Times, plot.Width, i => X(data.Times[i]), plot.Bottom + 14, zone);

        for (var s = 0; s < data.Series.Count; s++)
        {
            var series = data.Series[s];
            var color = SeriesColor(options, s);
            using var line = Stroke(color, 1.75f);
            using var dot = Fill(color);
            using var path = new SKPathBuilder();
            var drawing = false;
            for (var i = 0; i < data.Times.Length; i++)
            {
                if (series.Values[i] is not { } v)
                {
                    drawing = false;
                    continue;
                }

                var point = new SKPoint(X(data.Times[i]), Y(v));
                var alone = (i == 0 || series.Values[i - 1] is null) && (i == data.Times.Length - 1 || series.Values[i + 1] is null);
                if (alone)
                {
                    canvas.DrawCircle(point, 2.5f, dot);
                }

                if (drawing)
                {
                    path.LineTo(point);
                }
                else
                {
                    path.MoveTo(point);
                    drawing = true;
                }
            }

            using (var drawn = path.Detach())
            {
                canvas.DrawPath(drawn, line);
            }
        }

        if (legendHeight > 0)
        {
            var x = body.Left;
            var y = body.Bottom - 4;
            for (var s = 0; s < data.Series.Count; s++)
            {
                var label = data.Series[s].Label;
                var width = Math.Min(MeasureText(label, 10), 200) + 18;
                var more = data.Series.Count - s - 1 + data.Hidden;
                if (x + width > body.Right - (more > 0 ? 60 : 0))
                {
                    Text(canvas, string.Create(CultureInfo.InvariantCulture, $"+{data.Series.Count - s + data.Hidden} more"), x, y, 10, Muted);
                    return;
                }

                using (var swatch = Fill(SeriesColor(options, s)))
                {
                    canvas.DrawRoundRect(SKRect.Create(x, y - 8, 8, 8), 2, 2, swatch);
                }

                Text(canvas, label, x + 12, y, 10, Foreground, maxWidth: 200);
                x += width + 8;
            }

            if (data.Hidden > 0)
            {
                Text(canvas, string.Create(CultureInfo.InvariantCulture, $"+{data.Hidden} more"), x, y, 10, Muted);
            }
        }
    }

    private static void DrawPie(SKCanvas canvas, SKRect body, CategoryData data, PanelOptions? options)
    {
        var positive = data.Items.Where(c => c.Value > 0).ToList();
        var total = positive.Sum(c => c.Value);
        var diameter = Math.Min(body.Height - 4, body.Width * 0.45f);

        // Beside its legend, or above it in the narrowest panels.
        const float MinLegendWidth = 90;
        var stacked = body.Width - diameter - 18 < MinLegendWidth;
        if (stacked)
        {
            diameter = Math.Min(body.Width - 4, body.Height * 0.4f);
        }

        var radius = diameter / 2;
        var center = stacked ? new SKPoint(body.MidX, body.Top + radius + 2) : new SKPoint(body.Left + radius + 2, body.MidY);
        var oval = new SKRect(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius);
        var start = -90f;
        var donut = options?.Donut == true;
        for (var i = 0; i < data.Items.Count; i++)
        {
            var item = data.Items[i];
            if (item.Value <= 0)
            {
                continue;
            }

            var sweep = (float)(item.Value / total * 360);
            using var paint = Fill(item.Other ? Muted : SeriesColor(options, i));
            canvas.DrawArc(oval, start, sweep, true, paint);
            if (sweep < 360)
            {
                using var edge = Stroke(Background, 1.5f);
                canvas.DrawArc(oval, start, sweep, true, edge);
            }

            start += sweep;
        }

        if (donut)
        {
            using var hole = Fill(Background);
            canvas.DrawCircle(center, radius * 0.6f, hole);

            var size = Math.Clamp(diameter * 0.11f, 9, 28);
            WholeText(canvas, PanelData.FormatNumber(total), center.X, center.Y + (size * 0.36f), size, Foreground, radius * 1.05f, bold: true, align: SKTextAlign.Center);
        }

        if (stacked)
        {
            DrawPieLegendBelow(canvas, new SKRect(body.Left, oval.Bottom + 4, body.Right, body.Bottom), data, total, options);
            return;
        }

        // The entries that fit, and a line for how many don't.
        var x = oval.Right + 16;
        var rowHeight = 18f;
        var listed = Fitting(data, body.Height, rowHeight);
        var more = NotShown(data, listed);
        var y = body.MidY - ((listed + (more is null ? 0 : 1)) * rowHeight / 2) + 12;
        for (var i = 0; i < listed; i++)
        {
            var item = data.Items[i];
            using (var swatch = Fill(item.Other ? Muted : SeriesColor(options, i)))
            {
                canvas.DrawRoundRect(SKRect.Create(x, y - 9, 9, 9), 2, 2, swatch);
            }

            var value = PanelData.FormatNumber(item.Value) + Share(item, total);

            // The label whole, without the share where that takes it; then some of the label, the value smaller.
            var room = body.Right - x - 14 - 8 - 20;
            if (MeasureText(value, 11) > Math.Min(room, body.Right - x - 14 - 8 - MeasureText(item.Label, 11)))
            {
                value = PanelData.FormatNumber(item.Value);
            }

            var valueWidth = Math.Min(room, MeasureText(value, 11));
            WholeText(canvas, value, body.Right, y, 11, Muted, room, align: SKTextAlign.Right);
            Text(canvas, item.Label, x + 14, y, 11, Foreground, maxWidth: body.Right - x - 14 - valueWidth - 8);
            y += rowHeight;
        }

        if (more is not null)
        {
            var width = body.Right - x;
            Text(canvas, MeasureText(more, 10) <= width ? more : NotShown(data, listed, brief: true)!, x, y, 10, Muted, maxWidth: width);
        }
    }

    // Each entry on two lines: its label, then its value (whole).
    private static void DrawPieLegendBelow(SKCanvas canvas, SKRect area, CategoryData data, double total, PanelOptions? options)
    {
        const float EntryHeight = 26, Indent = 12;
        var listed = Fitting(data, area.Height, EntryHeight);
        var width = area.Width - Indent;
        var y = area.Top + 10;
        for (var i = 0; i < listed; i++)
        {
            var item = data.Items[i];
            using (var swatch = Fill(item.Other ? Muted : SeriesColor(options, i)))
            {
                canvas.DrawRoundRect(SKRect.Create(area.Left, y - 8, 8, 8), 2, 2, swatch);
            }

            Text(canvas, item.Label, area.Left + Indent, y, 10, Foreground, maxWidth: width);
            var value = PanelData.FormatNumber(item.Value);
            var shared = value + Share(item, total);
            WholeText(canvas, MeasureText(shared, 10) <= width ? shared : value, area.Left + Indent, y + 12, 10, Muted, width);
            y += EntryHeight;
        }

        if (NotShown(data, listed) is { } more)
        {
            Text(canvas, MeasureText(more, 10) <= area.Width ? more : NotShown(data, listed, brief: true)!, area.Left, y, 10, Muted, maxWidth: area.Width);
        }
    }

    private static string Share(Category item, double total) =>
        item.Value > 0 && total > 0 ? " · " + (item.Value / total).ToString("0.#%", CultureInfo.InvariantCulture) : "";

    /// <summary>How many of the categories fit at <paramref name="rowHeight"/> each, with a row left for <see cref="NotShown"/> if it has something to say.</summary>
    internal static int Fitting(CategoryData data, float height, float rowHeight)
    {
        var rows = (int)(height / rowHeight);
        return data.Items.Count + (data.Hidden > 0 ? 1 : 0) <= rows ? data.Items.Count : Math.Clamp(rows - 1, 1, data.Items.Count);
    }

    /// <summary>What is missing when only the first <paramref name="listed"/> categories are drawn (<paramref name="brief"/>: for a narrow panel); null if nothing is.</summary>
    internal static string? NotShown(CategoryData data, int listed, bool brief = false)
    {
        // "Other" stands for several groups, so it isn't counted as one.
        var other = data.Items.Skip(listed).Any(c => c.Other);
        var count = data.Hidden + data.Items.Skip(listed).Count(c => !c.Other);
        return (count, other) switch
        {
            (0, false) => null,
            (0, true) => brief ? "+Other" : "Other not shown",
            _ when brief => string.Create(CultureInfo.InvariantCulture, $"+{count:N0}{(other ? ", Other" : " more")}"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{count:N0} more{(other ? " and Other" : "")} not shown"),
        };
    }

    /// <summary>A number in thousands, millions, billions or trillions (12.35M), as a chart's axis writes one too long for it.</summary>
    internal static string Compact(double value)
    {
        var (unit, suffix) = Math.Abs(value) switch
        {
            >= 1e15 or < 1e3 => (1, ""),
            >= 1e12 => (1e12, "T"),
            >= 1e9 => (1e9, "B"),
            >= 1e6 => (1e6, "M"),
            _ => (1e3, "K"),
        };
        return (value / unit).ToString(Math.Abs(value) is >= 1e15 or (> 0 and < 0.01) ? "0.##E+0" : $"#,##0.##{suffix}", CultureInfo.InvariantCulture);
    }

    // The bars' values, and the size (all alike) at which each is whole within width: in thousands, millions, … where that
    // would be too small to read. Not to be drawn under MinWholeSize.
    private static (IReadOnlyList<string> Texts, float Size) WholeValues(IReadOnlyList<Category> items, float size, float width)
    {
        var full = items.Select(c => PanelData.FormatNumber(c.Value)).ToList();
        var fits = full.Min(v => WholeSize(v, size, width));
        if (fits >= 6)
        {
            return (full, fits);
        }

        var compact = items.Select(c => Compact(c.Value)).ToList();
        return (compact, Math.Max(0.1f, compact.Min(v => WholeSize(v, size, width))));
    }

    private static void DrawBars(SKCanvas canvas, SKRect body, CategoryData data, PanelOptions? options)
    {
        if (data.Items.Count == 0)
        {
            // Groups, none with a number (an average of a property that is never one).
            Text(canvas, "No data in this time range.", body.MidX, body.MidY, 12, Muted, align: SKTextAlign.Center);
            return;
        }

        var baseColor = Color(options?.Colors.FirstOrDefault(), Palette[0]);
        SKColor ColorOf(Category c) => c.Other ? Muted : ThresholdFor(c.Value, options?.Thresholds) is { } t ? Color(t.Color, baseColor) : baseColor;
        var max = Math.Max(0, data.Items.Max(c => c.Value));
        var min = Math.Min(0, data.Items.Min(c => c.Value));
        var range = max - min == 0 ? 1 : max - min;

        // Horizontal bars any closer write over each other: those that fit, and a line for how many don't.
        const float MinRowHeight = 14;
        var items = data.Items.Take(options?.Orientation == BarOrientation.Vertical ? data.Items.Count : Fitting(data, body.Height, MinRowHeight)).ToList();
        var more = NotShown(data, items.Count);
        var footer = more is null ? 0 : MinRowHeight;

        if (options?.Orientation == BarOrientation.Vertical)
        {
            var plot = new SKRect(body.Left, body.Top + 14, body.Right, body.Bottom - 16 - footer);
            var slot = plot.Width / items.Count;
            var bar = Math.Max(2, slot * 0.7f);
            var zero = plot.Bottom - (float)(-min / range * plot.Height);

            var (values, valueSize) = WholeValues(items, 10, slot - 2);
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var x = plot.Left + (slot * i) + ((slot - bar) / 2);
                var top = plot.Bottom - (float)((item.Value - min) / range * plot.Height);
                using var paint = Fill(ColorOf(item));
                canvas.DrawRect(new SKRect(x, Math.Min(top, zero), x + bar, Math.Max(top, zero)), paint);
                if (valueSize >= MinWholeSize)
                {
                    Text(canvas, values[i], x + (bar / 2), Math.Min(top, zero) - 3, valueSize, Muted, align: SKTextAlign.Center);
                }

                Text(canvas, item.Label, x + (bar / 2), plot.Bottom + 12, 10, Foreground, align: SKTextAlign.Center, maxWidth: slot - 2);
            }
        }
        else
        {
            var rowHeight = Math.Min(24, (body.Height - footer) / items.Count);
            var labelWidth = Math.Min(body.Width * 0.3f, items.Max(c => MeasureText(c.Label, 11)) + 8);
            const float MinPlot = 10;
            var (values, valueSize) = WholeValues(items, 11, body.Width - labelWidth - MinPlot - 8);
            var valueWidth = values.Max(v => MeasureText(v, valueSize)) + 8;
            var plotLeft = body.Left + labelWidth;
            var plotWidth = Math.Max(MinPlot, body.Width - labelWidth - valueWidth);
            var zero = plotLeft + (float)(-min / range * plotWidth);
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var y = body.Top + (rowHeight * i);
                var end = plotLeft + (float)((item.Value - min) / range * plotWidth);
                var middle = y + (rowHeight / 2);
                Text(canvas, item.Label, body.Left, middle + 4, 11, Foreground, maxWidth: labelWidth - 8);
                using var paint = Fill(ColorOf(item));
                canvas.DrawRoundRect(new SKRect(Math.Min(zero, end), y + (rowHeight * 0.18f), Math.Max(zero, end), y + (rowHeight * 0.82f)), 2, 2, paint);
                if (valueSize >= MinWholeSize)
                {
                    Text(canvas, values[i], Math.Max(zero, end) + 4, middle + 4, valueSize, Muted);
                }
            }
        }

        if (more is not null)
        {
            Text(canvas, more, body.Left, body.Bottom - 2, 10, Muted);
        }
    }

    private static void DrawHeatmap(SKCanvas canvas, SKRect body, HeatmapData data, PanelOptions? options, TimeZoneInfo zone)
    {
        var color = Color(options?.Colors.FirstOrDefault(), Palette[0]);
        // Numbers get more room than texts, which are cut.
        var widest = data.Buckets.Max(b => MeasureText(b, 10)) + 6;
        var number = data.Buckets.Where((_, b) => data.WholeBuckets[b]).Select(b => MeasureText(b, 10) + 6).DefaultIfEmpty().Max();
        var labelWidth = Math.Min(widest, Math.Max(body.Width * 0.2f, Math.Min(body.Width * 0.45f, number * 0.6f)));
        var plot = new SKRect(body.Left + labelWidth, body.Top, body.Right, body.Bottom - 32);
        var cellWidth = plot.Width / data.Times.Length;
        var cellHeight = plot.Height / data.Buckets.Count;
        const float MinShade = 0.25f;
        for (var b = 0; b < data.Buckets.Count; b++)
        {
            // Higher buckets on top.
            var top = plot.Bottom - ((b + 1) * cellHeight);
            for (var t = 0; t < data.Times.Length; t++)
            {
                if (data.Cells[b][t] is not { } value || value <= 0 || data.Max <= 0)
                {
                    continue;
                }

                var shade = MinShade + ((1 - MinShade) * (float)(value / data.Max));
                using var paint = Fill(color.WithAlpha((byte)(255 * Math.Clamp(shade, 0, 1))));
                canvas.DrawRect(SKRect.Create(plot.Left + (t * cellWidth), top, Math.Max(0.5f, cellWidth - 0.5f), Math.Max(0.5f, cellHeight - 0.5f)), paint);
            }
        }

        var every = Math.Max(1, (int)Math.Ceiling(12 / cellHeight));
        for (var b = 0; b < data.Buckets.Count; b += every)
        {
            var middle = plot.Bottom - ((b + 0.5f) * cellHeight);
            if (data.WholeBuckets[b])
            {
                WholeText(canvas, data.Buckets[b], plot.Left - 6, middle + 3.5f, 10, Muted, labelWidth - 6, align: SKTextAlign.Right);
            }
            else
            {
                Text(canvas, data.Buckets[b], plot.Left - 6, middle + 3.5f, 10, Muted, align: SKTextAlign.Right, maxWidth: labelWidth - 6);
            }
        }

        DrawTimeLabels(canvas, data.Times, plot.Width, i => plot.Left + ((i + 0.5f) * cellWidth), plot.Bottom + 13, zone);

        // The scale: what the shades stand for. Its ends come first, then the shades between them, then what is counted; from
        // the panel's edge where they don't fit under the cells.
        const float MinRamp = 12;
        var most = PanelData.FormatNumber(data.Max);
        var ends = MeasureText("0", 10) + 4 + 4 + MeasureText(most, 10);
        var x = ends + MinRamp > plot.Width ? body.Left : plot.Left;
        var ramp = Math.Clamp(body.Right - x - ends, MinRamp, Math.Max(MinRamp, Math.Min(64, plot.Width / 3)));
        var y = body.Bottom - 3;
        var room = body.Right - x - ends - ramp - 8;
        if (room >= 20)
        {
            x += Text(canvas, data.Aggregate, x, y, 10, Muted, maxWidth: room) + 8;
        }

        x += Text(canvas, "0", x, y, 10, Muted) + 4;
        using (var shader = SKShader.CreateLinearGradient(new SKPoint(x, 0), new SKPoint(x + ramp, 0), [color.WithAlpha(0), color], SKShaderTileMode.Clamp))
        using (var paint = Fill(color))
        {
            paint.Shader = shader;
            canvas.DrawRoundRect(SKRect.Create(x, y - 8, ramp, 8), 2, 2, paint);
        }

        x += ramp + 4;
        WholeText(canvas, most, x, y, 10, Muted, body.Right - x);
    }

    private static string CellText(object? value, TimeZoneInfo zone) => value switch
    {
        double number => PanelData.FormatNumber(number),
        DateTimeOffset time => TimeZoneInfo.ConvertTime(time, zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        _ => PanelData.FormatValue(value),
    };

    /// <summary>
    /// The widths of a table's columns, adding up to at most <paramref name="available"/>: as wide as they would be
    /// (<paramref name="natural"/>), or all the wider ones as wide as each other, but none under the width it needs
    /// (<paramref name="least"/>: a number's or time's cells whole, as one cut short reads as another, and enough of a text
    /// to tell it by). The last columns are left out where those don't fit.
    /// </summary>
    internal static float[] ColumnWidths(IReadOnlyList<float> natural, IReadOnlyList<float> least, float available)
    {
        var count = natural.Count;
        while (count > 1 && least.Take(count).Sum() > available)
        {
            count--;
        }

        if (count == 1)
        {
            return [Math.Min(natural[0], available)];
        }

        var widths = natural.Take(count).ToArray();
        if (widths.Sum() <= available)
        {
            return widths;
        }

        // An equal share for each, those it doesn't suit set aside (at what they need, or what they would be) until it
        // suits the rest.
        var sharing = Enumerable.Range(0, count).ToList();
        while (sharing.Count > 0)
        {
            var share = (available - Enumerable.Range(0, count).Except(sharing).Sum(i => widths[i])) / sharing.Count;
            foreach (var i in sharing)
            {
                widths[i] = Math.Clamp(share, least[i], natural[i]);
            }

            var over = sharing.Sum(i => widths[i] - share);
            if (sharing.RemoveAll(i => over >= 0 ? widths[i] > share : widths[i] < share) == 0)
            {
                break;
            }
        }

        return widths;
    }

    private static void DrawTable(SKCanvas canvas, SKRect body, PanelResult panel, TimeZoneInfo zone, string note)
    {
        var top = body.Top;
        if (note.Length > 0)
        {
            Text(canvas, note, body.Left, top + 10, 11, Muted, maxWidth: body.Width);
            top += 18;
        }

        var result = panel.Result;
        var columns = result.Columns;
        if (columns.Count == 0)
        {
            return;
        }

        const float RowHeight = 18;
        var rows = result.Rows.Count;
        var shownRows = Shown();
        var texts = result.Rows.Take(shownRows).Select(r => r.Select(v => CellText(v, zone)).ToArray()).ToList();

        // As wide as their content (header and rows shown), or what there is room for, numbers and times (an attribute's
        // numbers too, in a column of any values) whole, at the 8 units between columns.
        var cells = texts.Select(t => t.Select(v => MeasureText(v, 11) + 16).ToArray()).ToList();
        var natural = columns.Select((c, i) => Math.Max(MeasureText(c.Name, 11, bold: true) + 16, cells.Select(r => r[i]).DefaultIfEmpty().Max())).ToArray();
        var least = columns.Select((_, i) => Math.Max(
            Math.Min(natural[i], 40),
            cells.Where((_, r) => PanelData.IsWhole(result.Rows[r][i])).Select(r => r[i] - 8).DefaultIfEmpty().Max())).ToArray();
        var widths = ColumnWidths(natural, least, body.Width);
        if (widths.Length < columns.Count)
        {
            var hidden = columns.Count - widths.Length;
            Text(canvas, string.Create(CultureInfo.InvariantCulture, $"{hidden:N0} more column{(hidden == 1 ? "" : "s")} not shown"), body.Left, top + 10, 11, Muted, maxWidth: body.Width);
            top += 18;
            shownRows = Shown();
            texts = [.. texts.Take(shownRows)];
        }

        // Between a column and the next one.
        var gap = widths.Length > 1 ? 8 : 0;
        var x = body.Left;
        var y = top + 12;
        for (var i = 0; i < widths.Length; i++)
        {
            var numeric = columns[i].Type == ColumnType.Number;
            Text(canvas, columns[i].Name, numeric ? x + widths[i] - gap : x, y, 11, Muted, bold: true, align: numeric ? SKTextAlign.Right : SKTextAlign.Left, maxWidth: widths[i] - gap);
            x += widths[i];
        }

        using (var line = Stroke(Border, 1))
        {
            canvas.DrawLine(body.Left, y + 5, body.Right, y + 5, line);
        }

        for (var r = 0; r < texts.Count; r++)
        {
            var row = texts[r];
            y += RowHeight;
            x = body.Left;
            for (var i = 0; i < widths.Length; i++)
            {
                var numeric = columns[i].Type == ColumnType.Number;
                var (at, align, room) = (numeric ? x + widths[i] - gap : x, numeric ? SKTextAlign.Right : SKTextAlign.Left, widths[i] - gap);
                if (PanelData.IsWhole(result.Rows[r][i]))
                {
                    // Smaller only where it is the only column and wider than the panel.
                    WholeText(canvas, row[i], at, y, 11, Foreground, room, align: align);
                }
                else
                {
                    Text(canvas, row[i], at, y, 11, result.Rows[r][i] is null ? Muted : Foreground, align: align, maxWidth: room);
                }

                x += widths[i];
            }
        }

        if (shownRows < rows || result.Truncated)
        {
            y += RowHeight;
            var more = rows - shownRows;
            var text = more > 0
                ? $"…and {more.ToString("N0", CultureInfo.InvariantCulture)} more row{(more == 1 ? "" : "s")}{(result.Truncated ? " (and more not returned)" : "")}"
                : "…and more rows not returned";
            Text(canvas, text, body.Left, y, 11, Muted, maxWidth: body.Width);
        }
        else if (rows == 0)
        {
            Text(canvas, "No rows.", body.Left, y + RowHeight, 11, Muted);
        }

        // The rows there is room for, with a line for how many more there are.
        int Shown()
        {
            var capacity = Math.Max(0, (int)((body.Bottom - top - RowHeight) / RowHeight));
            return rows > capacity ? Math.Max(0, capacity - 1) : rows;
        }
    }
}
