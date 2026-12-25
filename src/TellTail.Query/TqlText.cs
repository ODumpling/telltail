using System.Globalization;

namespace TellTail.Query;

/// <summary>
/// What <c>to_text(value)</c> gives for a number (see <see cref="TqlFunction.ToText"/>), as the stores compute it: the same
/// steps on doubles and integers, never a double's own text (whose shortest form differs between engines).
/// </summary>
public static class TqlText
{
    /// <summary>The most decimals a fraction is written with.</summary>
    public const int Decimals = 6;

    /// <summary>
    /// <paramref name="number"/> as text: a whole number from -2^63 to below 2^64 as its integer digits (<c>-0</c> as
    /// <c>0</c>); any other finite one as <c>[-]i[.ffffff]</c>, its fraction rounded half away from zero to at most
    /// <see cref="Decimals"/> decimals (built from integers: <c>f = floor((a - trunc(a)) * 1e6 + 0.5)</c> of its size
    /// <c>a</c>), trailing zeros trimmed, without <c>.</c> when none is left and without <c>-</c> when it is <c>0</c>; null
    /// for a whole number past that range or one that isn't finite.
    /// </summary>
    public static string? Number(double number)
    {
        if (!double.IsFinite(number))
        {
            return null;
        }

        if (number == Math.Truncate(number))
        {
            return number switch
            {
                >= -9.223372036854775808e18 and < 9.223372036854775808e18 => ((long)number).ToString(CultureInfo.InvariantCulture),
                >= 0 and < 1.8446744073709551616e19 => ((ulong)number).ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
        }

        // A number with a fraction is below 2^52 in size, so its integer part fits a long exactly.
        var size = Math.Abs(number);
        var integer = Math.Truncate(size);
        var fraction = Math.Floor(((size - integer) * 1e6) + 0.5);
        if (fraction == 1e6)
        {
            (integer, fraction) = (integer + 1, 0);
        }

        var text = ((long)integer).ToString(CultureInfo.InvariantCulture);
        if (fraction > 0)
        {
            text += "." + ((long)fraction).ToString("D6", CultureInfo.InvariantCulture).TrimEnd('0');
        }

        return number < 0 && (integer > 0 || fraction > 0) ? "-" + text : text;
    }

    /// <summary>An integer (a JSON integer of the 64-bit range) as its digits.</summary>
    public static string Integer(Int128 integer) => integer.ToString(CultureInfo.InvariantCulture);
}
