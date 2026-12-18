using SkiaSharp;

namespace TellTail.Reports;

/// <summary>
/// The fonts reports are drawn with: Inter (bundled, SIL Open Font License), so the output looks the same on every
/// platform and needs no system fonts (the Docker image has none). Text with a character Inter lacks is drawn with a
/// system font that has it, where the platform offers one (Windows, a Linux host with fonts installed); otherwise the
/// missing characters show as boxes.
/// </summary>
internal static class ReportFonts
{
    public static readonly SKTypeface Regular = Load("Inter-Regular.ttf");

    public static readonly SKTypeface SemiBold = Load("Inter-SemiBold.ttf");

    private static SKTypeface Load(string name)
    {
        using var stream = typeof(ReportFonts).Assembly.GetManifestResourceStream("TellTail.Reports.Fonts." + name)
            ?? throw new InvalidOperationException($"The report font {name} is missing from the assembly.");
        using var data = SKData.Create(stream);
        return SKTypeface.FromData(data) ?? throw new InvalidOperationException($"The report font {name} could not be read.");
    }

    /// <summary>A font of <paramref name="size"/> that can draw <paramref name="text"/>, as far as one can.</summary>
    public static SKFont For(string text, float size, bool bold)
    {
        var typeface = bold ? SemiBold : Regular;
        var font = new SKFont(typeface, size) { Edging = SKFontEdging.Antialias, Subpixel = true };
        if (text.Length == 0 || font.ContainsGlyphs(text))
        {
            return font;
        }

        // The first character Inter lacks picks a fallback for the whole text (one font per text keeps it simple).
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value < 0x20 || font.ContainsGlyphs(rune.ToString()))
            {
                continue;
            }

            try
            {
                if (SKFontManager.Default.MatchCharacter(rune.Value) is { } fallback)
                {
                    font.Dispose();
                    return new SKFont(fallback, size) { Edging = SKFontEdging.Antialias, Subpixel = true };
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // No font manager (a platform without system fonts): keep Inter.
            }

            break;
        }

        return font;
    }
}
