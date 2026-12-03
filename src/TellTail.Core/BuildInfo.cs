using System.Reflection;

namespace TellTail.Core;

/// <summary>Product name, version and source commit, read from assembly metadata stamped at build time.</summary>
public sealed record BuildInfo(string Name, string Version, string? Commit)
{
    public const string ProductName = "TellTail";

    public static BuildInfo FromAssembly(Assembly assembly)
    {
        // The SDK stamps "<version>+<commit sha>" when building from a git checkout.
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";

        var plus = informational.IndexOf('+');
        if (plus < 0)
        {
            return new BuildInfo(ProductName, informational, null);
        }

        var commit = informational[(plus + 1)..];
        return new BuildInfo(ProductName, informational[..plus], commit.Length > 7 ? commit[..7] : commit);
    }
}
