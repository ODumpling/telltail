using System.Text.RegularExpressions;

namespace TellTail.Query.Sql;

/// <summary>
/// How a ClickHouse statement's bound values are sent so that the request stays within the fields ClickHouse takes.
/// The .NET driver sends each parameter as a field of its own (<c>param_name=value</c> in the request URL), next to a few
/// fields of its own and the query's settings, and ClickHouse 26.1 and later refuse a request of more than
/// <see cref="MaxFields"/> (<c>http_max_fields</c>, a server setting read before the query's own: "HTML Form
/// Exception: Too many form fields"). A filter of about 1,000 different values or more (four <c>in</c> lists of 250
/// numbers, fifty signals of their own values) would reach that (#327).
/// </summary>
/// <remarks>
/// Past the limit, <see cref="Pack"/> sends the values the SQL reads least in arrays, one array parameter per few
/// values of a type, each read where the value was as an element of its array (<c>{tql_a0:Array(String)}[3]</c>): still
/// bound, never inlined. ClickHouse writes an array parameter out in full at each placeholder, so a value read many
/// times stays a parameter of its own, and arrays are as short as fit (2 values each when that is enough, doubling as
/// needed). A packed value takes fewer characters in the URL than it does alone (no name of its own), so
/// <see cref="ClickHouseDialect.UrlLength"/> of the unpacked parameters still counts at least what is sent.
/// </remarks>
public static partial class ClickHouseParameters
{
    /// <summary>
    /// Most fields of a request ClickHouse 26.1 and later take: 1,001 or more are refused (measured on 26.9 and 26.11 by
    /// the conformance test <c>The_field_limit_is_past_what_the_store_sends</c>; 25.8 takes 4,000 and more).
    /// </summary>
    public const int MaxFields = 1000;

    /// <summary>
    /// Fields the driver may send besides parameters, settings and roles: compression, format, database, query id, JSON
    /// modes, session and execution time (6 as the store sends a read), rounded up. Settings and roles are counted as the
    /// connection and the read set them (<c>ClickHouseEventStore.ParameterBudget</c>).
    /// </summary>
    public const int DriverFields = 10;

    /// <summary>The most bytes an array parameter takes in the URL, well within <c>http_max_field_value_size</c> (128 KiB).</summary>
    public const int MaxArrayLength = 64 * 1024;

    // Arrays hold at most this many values: past it each placeholder of the array writes out more than it saves.
    private const int MaxChunk = 1024;

    /// <summary>
    /// The start of the names of the array parameters <see cref="Pack"/> adds, then a counter (the translator's are its
    /// prefix and a counter only).
    /// </summary>
    public const string ArrayPrefix = "tql_a";

    // The types the translator binds (ISqlDialect.Parameter): the only ones packed.
    private static readonly HashSet<string> Packable = [.. Enum.GetValues<SqlType>().Select(Type)];

    /// <summary>
    /// <paramref name="sql"/> and <paramref name="parameters"/> as they are when there are at most
    /// <paramref name="maxParameters"/>; otherwise with the fewest values packed into arrays (see the remarks) that bring
    /// them within it. Only parameters <paramref name="packable"/> accepts (by name) are packed, of a type the translator
    /// binds and placed with that one type wherever the SQL reads them; if packing all of them can't bring the count
    /// within the limit, they are all packed and the count is what it comes to.
    /// </summary>
    public static SqlStatement Pack(string sql, IReadOnlyList<SqlParameter> parameters, int maxParameters, Func<string, bool> packable)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(packable);
        var excess = parameters.Count - Math.Max(maxParameters, 0);
        if (excess <= 0)
        {
            return new SqlStatement(sql, parameters);
        }

        // Each placeholder's name: how often the SQL reads it and as what type (null when as more than one).
        var placed = new Dictionary<string, (string? Type, int Reads)>(StringComparer.Ordinal);
        foreach (Match match in Placeholder().Matches(sql))
        {
            var (name, type) = (match.Groups["name"].Value, match.Groups["type"].Value);
            placed[name] = placed.TryGetValue(name, out var seen)
                ? (seen.Type == type ? type : null, seen.Reads + 1)
                : (type, 1);
        }

        var candidates = parameters
            .Select((parameter, index) => (Parameter: parameter, Index: index))
            .Where(p => p.Parameter.Value is not null && packable(p.Parameter.Name)
                && placed.TryGetValue(p.Parameter.Name, out var at) && at.Type is { } type && Packable.Contains(type))
            .Select(p => (p.Parameter, p.Index, Type: placed[p.Parameter.Name].Type!, Reads: placed[p.Parameter.Name].Reads, Length: ElementLength(p.Parameter.Value!)))
            .Where(p => p.Length <= MaxArrayLength)
            .OrderBy(p => p.Reads).ThenBy(p => p.Length).ThenBy(p => p.Index)
            .ToList();

        List<List<int>> arrays = [];
        for (var chunk = 2; ; chunk *= 2)
        {
            var saved = Plan(candidates.Select(c => (c.Type, c.Length)).ToList(), chunk, excess, arrays);
            if (saved >= excess || chunk >= MaxChunk)
            {
                break;
            }
        }

        // An array of one value saves nothing: that value stays as it is.
        arrays.RemoveAll(a => a.Count < 2);
        if (arrays.Count == 0)
        {
            return new SqlStatement(sql, parameters);
        }

        var names = new HashSet<string>(parameters.Select(p => p.Name), StringComparer.Ordinal);
        var packed = new Dictionary<string, string>(StringComparer.Ordinal);
        var removed = new HashSet<int>();
        var added = new List<SqlParameter>();
        var counter = 0;
        foreach (var array in arrays)
        {
            string name;
            do
            {
                name = ArrayPrefix + counter++;
            }
            while (names.Contains(name));

            var type = candidates[array[0]].Type;
            var values = new object?[array.Count];
            for (var i = 0; i < array.Count; i++)
            {
                var candidate = candidates[array[i]];
                values[i] = candidate.Parameter.Value;
                removed.Add(candidate.Index);
                packed[candidate.Parameter.Name] = $"{{{name}:Array({type})}}[{i + 1}]";
            }

            added.Add(new SqlParameter(name, values));
        }

        var rewritten = Placeholder().Replace(sql, match => packed.TryGetValue(match.Groups["name"].Value, out var element) ? element : match.Value);
        return new SqlStatement(rewritten, [.. parameters.Where((_, i) => !removed.Contains(i)), .. added]);
    }

    // Groups the candidates (in order, each its type and length) into arrays of up to chunk values of one type and
    // MaxArrayLength characters, until they save excess fields (or all are placed); arrays get the candidates' indexes.
    // Returns the fields saved: each value after an array's first.
    private static int Plan(List<(string Type, int Length)> candidates, int chunk, int excess, List<List<int>> arrays)
    {
        arrays.Clear();
        var open = new Dictionary<string, (List<int> Array, int Length)>(StringComparer.Ordinal);
        var saved = 0;
        for (var i = 0; i < candidates.Count && saved < excess; i++)
        {
            var (type, length) = candidates[i];
            if (open.TryGetValue(type, out var current) && current.Array.Count < chunk && current.Length + length <= MaxArrayLength)
            {
                current.Array.Add(i);
                open[type] = (current.Array, current.Length + length);
                saved++;
            }
            else
            {
                List<int> array = [i];
                arrays.Add(array);
                open[type] = (array, "[]".Length + length);
            }
        }

        return saved;
    }

    // At least the characters a value takes in an array in the URL: as it does alone (UrlLength's count, less the name
    // and its &param_=), plus its quotes (%27 each) and the comma (%2C) between elements.
    private static int ElementLength(object value) =>
        (int)Math.Min(int.MaxValue, ClickHouseDialect.UrlLength([new SqlParameter("", value)]) - "&param_=".Length + 9);

    private static string Type(SqlType type)
    {
        var placeholder = ClickHouseDialect.Instance.Parameter("x", type);
        return placeholder["{x:".Length..^1];
    }

    // A placeholder as the driver finds it: {name:Type}, a type with no braces.
    [GeneratedRegex(@"\{(?<name>[A-Za-z_][A-Za-z0-9_]*):(?<type>[^{}]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
