namespace TellTail.Core.Redaction;

/// <summary>What happens to a property whose name matches a redaction rule.</summary>
public enum RedactionAction
{
    /// <summary>The value is replaced with <see cref="RedactionRule.MaskText"/>; the property stays.</summary>
    Mask,

    /// <summary>The property is removed.</summary>
    Drop,

    /// <summary>The property is left alone: lets an API key's rules exempt a property from the default rules.</summary>
    Keep,
}

/// <summary>
/// Masks or drops properties at ingest whose name matches <see cref="Pattern"/>: a glob (<c>*</c> any run of characters,
/// <c>?</c> one character), matched case-insensitively against the whole name of a property or of any key nested in its value.
/// </summary>
public sealed record RedactionRule(string Pattern, RedactionAction Action)
{
    public const int MaxPatternLength = 200;

    public const int MaxRules = 200;

    public const string MaskText = "[REDACTED]";

    /// <summary>Common secret names, the default rules on a new server.</summary>
    public static IReadOnlyList<RedactionRule> Defaults { get; } =
    [
        .. new[]
        {
            "*password*", "*passwd*", "pwd", "*secret*", "*token", "*authorization*", "*cookie*", "*api?key*", "*apikey*",
            "*credential*", "*private?key*", "*privatekey*", "*connection?string*", "*connectionstring*", "*card?number*",
            "*cardnumber*", "cvv",
        }.Select(pattern => new RedactionRule(pattern, RedactionAction.Mask)),
    ];
}
