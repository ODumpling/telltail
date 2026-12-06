using System.Text;
using System.Text.RegularExpressions;

namespace TellTail.Agent.Inputs;

/// <summary>
/// A file path pattern: <c>*</c> and <c>?</c> within one path segment, <c>**</c> for any number of folders. Matching is
/// case-insensitive on Windows and macOS, as their file systems usually are. Files are listed from <see cref="Root"/>, the
/// longest leading folder without wildcards.
/// </summary>
internal sealed class Glob
{
    private static readonly bool IgnoreCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private readonly Regex _regex;

    private Glob(string root, Regex regex, int depth)
    {
        Root = root;
        _regex = regex;
        Depth = depth;
    }

    /// <summary>The folder files are listed from.</summary>
    public string Root { get; }

    /// <summary>How many folders deep below <see cref="Root"/> files are listed (0: only its own files).</summary>
    public int Depth { get; }

    /// <summary>The pattern for an absolute <paramref name="pattern"/>; null when its first segment has wildcards (no root to list).</summary>
    public static Glob? Parse(string pattern)
    {
        var full = Normalize(pattern);
        var segments = full.Split('/');
        var literal = 0;
        while (literal < segments.Length - 1 && !HasWildcard(segments[literal]))
        {
            literal++;
        }

        if (literal == 0)
        {
            return null;
        }

        var root = string.Join('/', segments[..literal]);
        if (root.Length == 0 || root.EndsWith(':'))
        {
            // "/" or "C:": the file system root.
            root += "/";
        }

        // Folders below the root: any number for "**", else one per remaining folder segment.
        var rest = segments[literal..];
        var depth = rest.Any(s => s.Contains("**", StringComparison.Ordinal)) ? int.MaxValue : rest.Length - 1;
        return new Glob(Denormalize(root), ToRegex(full), depth);
    }

    /// <summary>A pattern that matches a file name, or the whole path when it has a folder separator.</summary>
    public static Func<string, bool> Matcher(string pattern)
    {
        var normalized = Normalize(pattern);
        if (normalized.Contains('/', StringComparison.Ordinal))
        {
            var regex = ToRegex(normalized);
            return path => regex.IsMatch(Normalize(path));
        }

        var name = ToRegex(normalized);
        return path => name.IsMatch(Path.GetFileName(path));
    }

    public bool IsMatch(string path) => _regex.IsMatch(Normalize(path));

    /// <summary>The matching files that exist now (unreadable folders skipped).</summary>
    public IEnumerable<string> Files()
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = Depth > 0,
            MaxRecursionDepth = Depth,
            IgnoreInaccessible = true,
            // Hidden files and folders too (such as ~/.pm2/logs); skipping folders would stop recursion.
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            MatchType = MatchType.Simple,
        };
        try
        {
            return Directory.EnumerateFiles(Root, "*", options).Where(IsMatch).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool HasWildcard(string segment) => segment.AsSpan().IndexOfAny('*', '?') >= 0;

    private static string Normalize(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private static string Denormalize(string path) => OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;

    private static Regex ToRegex(string pattern)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                // "**/" is zero or more folders; a trailing "**" anything below.
                if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                {
                    regex.Append("(?:[^/]*/)*");
                    i += 2;
                }
                else
                {
                    regex.Append(".*");
                    i++;
                }
            }
            else if (c == '*')
            {
                regex.Append("[^/]*");
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        regex.Append('$');
        var options = RegexOptions.CultureInvariant | (IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        return new Regex(regex.ToString(), options);
    }
}
