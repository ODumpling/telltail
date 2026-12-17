using System.Globalization;
using System.Text.RegularExpressions;
using TellTail.Query.Sql;

namespace TellTail.Query;

/// <summary>What <c>to_number(text)</c> gives (see <see cref="TqlFunction.ToNumber"/>), as the stores compute it.</summary>
public static partial class TqlNumber
{
    /// <summary>
    /// The number <paramref name="text"/> writes (the whole of it, as <see cref="ISqlDialect.NumberPattern"/>), parsed to
    /// the nearest double; null for other text or a number past a double's range.
    /// </summary>
    public static double? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Number().IsMatch(text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;
    }

    [GeneratedRegex(@"\A" + ISqlDialect.NumberPattern + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}
