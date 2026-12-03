using System.Text.RegularExpressions;

namespace TellTail.Docs;

/// <summary>
/// Reads the docs site's Markdown pages (copied next to the test assembly under <c>docs-site/</c>) so tests can check
/// that reference pages match the code.
/// </summary>
internal static partial class DocsSite
{
    public static string Read(string page) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs-site", page));

    /// <summary>Every <c>.md</c> page, as a path relative to the site root.</summary>
    public static IEnumerable<string> Pages()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "docs-site");
        return Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'));
    }

    /// <summary>Body rows of every Markdown table (header and separator rows skipped), as trimmed cells.</summary>
    public static IEnumerable<string[]> TableRows(string markdown)
    {
        var inTable = false;
        foreach (var line in markdown.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (!line.StartsWith('|'))
            {
                inTable = false;
                continue;
            }

            // \| is a literal pipe inside a cell.
            var cells = UnescapedPipe().Split(line.Trim().Trim('|')).Select(c => c.Trim().Replace("\\|", "|", StringComparison.Ordinal)).ToArray();
            if (!inTable)
            {
                inTable = true; // header row
                continue;
            }

            if (cells.All(c => SeparatorCell().IsMatch(c)))
            {
                continue;
            }

            yield return cells;
        }
    }

    /// <summary>The contents of <c>`code`</c> spans in a cell.</summary>
    public static IReadOnlyList<string> CodeSpans(string cell) => [.. CodeSpan().Matches(cell).Select(m => m.Groups[1].Value)];

    /// <summary>Fenced code blocks with the given language (<c>```tql</c>), as their lines.</summary>
    public static IEnumerable<string[]> CodeBlocks(string markdown, string language)
    {
        List<string>? block = null;
        foreach (var line in markdown.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (block is null)
            {
                if (line == "```" + language)
                {
                    block = [];
                }
            }
            else if (line.StartsWith("```", StringComparison.Ordinal))
            {
                yield return [.. block];
                block = null;
            }
            else
            {
                block.Add(line);
            }
        }
    }

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex UnescapedPipe();

    [GeneratedRegex(@"^:?-+:?$")]
    private static partial Regex SeparatorCell();

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex CodeSpan();
}
