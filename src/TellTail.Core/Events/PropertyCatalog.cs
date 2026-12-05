using System.Globalization;
using System.Text.Json;

namespace TellTail.Core.Events;

/// <summary>
/// Property names and common values seen in a sample of events, for query autocomplete. Attributes are listed by key
/// path (nested objects are walked; arrays are listed but not entered: their elements vary from event to event); resource
/// attributes by key. Both are ordered by how many sampled events have them, most first.
/// </summary>
/// <param name="Sampled">How many events were sampled.</param>
public sealed record PropertyCatalog(int Sampled, IReadOnlyList<AttributeSummary> Attributes, IReadOnlyList<ResourceSummary> Resource)
{
    /// <summary>Most attribute paths, and separately resource keys, listed.</summary>
    public const int MaxProperties = 500;

    /// <summary>Most values listed per property.</summary>
    public const int MaxValues = 10;

    /// <summary>Longest string value listed, in UTF-16 code units.</summary>
    public const int MaxValueLength = 100;

    /// <summary>Deepest attribute path walked.</summary>
    public const int MaxDepth = 8;

    // Distinct values tracked per property; later new values aren't counted, so very high-cardinality keys stay cheap.
    private const int MaxTracked = 100;

    public static PropertyCatalog Empty { get; } = new(0, [], []);

    /// <summary>Summarizes <paramref name="events"/>.</summary>
    public static PropertyCatalog FromEvents(IReadOnlyCollection<LogEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var attributes = new Dictionary<string, Tally<JsonElement>>(StringComparer.Ordinal);
        var resource = new Dictionary<string, Tally<string>>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal); // count each path once per event
            foreach (var (key, value) in e.Attributes)
            {
                Walk([key], value, attributes, seen);
            }

            foreach (var (key, value) in e.Resource)
            {
                var tally = Get(resource, key, () => new Tally<string>([key], StringComparer.Ordinal));
                tally.Events++;
                if (IsListable(value))
                {
                    tally.Add(value);
                }
            }
        }

        return new PropertyCatalog(
            events.Count,
            [.. Top(attributes.Values).Select(t => new AttributeSummary(t.Path, t.TopValues()))],
            [.. Top(resource.Values).Select(t => new ResourceSummary(t.Path[0], t.TopValues()))]);
    }

    private static void Walk(string[] path, JsonElement value, Dictionary<string, Tally<JsonElement>> attributes, HashSet<string> seen)
    {
        var id = string.Join('\0', path); // keys can't hold NUL
        var tally = Get(attributes, id, () => new Tally<JsonElement>(path, JsonValueComparer.Instance));
        if (seen.Add(id))
        {
            tally.Events++;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object when path.Length < MaxDepth:
                foreach (var property in value.EnumerateObject())
                {
                    Walk([.. path, property.Name], property.Value, attributes, seen);
                }

                break;
            case JsonValueKind.String when IsListable(value.GetString()!):
            case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                tally.Add(value.Clone()); // outlives the event's document
                break;
        }
    }

    // Values the single-line query editor can hold and that are short enough to be worth suggesting.
    private static bool IsListable(string value) =>
        value.Length is > 0 and <= MaxValueLength && value.AsSpan().IndexOfAny('\0', '\n', '\r') < 0;

    private static T Get<T>(Dictionary<string, T> tallies, string id, Func<T> create)
    {
        if (!tallies.TryGetValue(id, out var tally))
        {
            tallies[id] = tally = create();
        }

        return tally;
    }

    private static IEnumerable<Tally<T>> Top<T>(IEnumerable<Tally<T>> tallies)
        where T : notnull =>
        tallies.OrderByDescending(t => t.Events).ThenBy(t => string.Join('.', t.Path), StringComparer.OrdinalIgnoreCase).Take(MaxProperties);

    private sealed class Tally<T>(string[] path, IEqualityComparer<T> comparer)
        where T : notnull
    {
        private readonly Dictionary<T, int> _values = new(comparer);

        public string[] Path { get; } = path;

        public int Events { get; set; }

        public void Add(T value)
        {
            if (_values.TryGetValue(value, out var count))
            {
                _values[value] = count + 1;
            }
            else if (_values.Count < MaxTracked)
            {
                _values[value] = 1;
            }
        }

        // Most frequent first; ties keep first-seen order (OrderBy is stable).
        public IReadOnlyList<T> TopValues() => [.. _values.OrderByDescending(v => v.Value).Take(MaxValues).Select(v => v.Key)];
    }

    // Scalars by JSON type and value: 1 and 1.0 are one number, "1" is a different (string) value. An integer of 2^53 or
    // more in size is its own value (TQL compares it exactly), not the double it rounds to; a whole double of that size
    // stays a double (apart from the equal integer, which ingest never leaves next to it: it writes such doubles as integers).
    private sealed class JsonValueComparer : IEqualityComparer<JsonElement>
    {
        public static readonly JsonValueComparer Instance = new();

        public bool Equals(JsonElement x, JsonElement y) => Key(x) == Key(y);

        public int GetHashCode(JsonElement obj) => Key(obj).GetHashCode();

        private static (JsonValueKind, string?, double) Key(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Number when Integer(value) is { } integer && Int128.Abs(integer) >= 9007199254740992 =>
                (JsonValueKind.Number, integer.ToString(CultureInfo.InvariantCulture), 0),
            JsonValueKind.Number => value.TryGetDouble(out var number) ? (JsonValueKind.Number, null, number) : (JsonValueKind.Number, value.GetRawText(), 0),
            JsonValueKind.String => (JsonValueKind.String, value.GetString(), 0),
            _ => (value.ValueKind, null, 0),
        };

        private static Int128? Integer(JsonElement value) =>
            value.TryGetInt64(out var signed) ? signed : value.TryGetUInt64(out var unsigned) ? unsigned : null;
    }
}

/// <summary>An attribute key path and its most common scalar values (strings, numbers, booleans).</summary>
public sealed record AttributeSummary(IReadOnlyList<string> Path, IReadOnlyList<JsonElement> Values);

/// <summary>A resource attribute key and its most common values.</summary>
public sealed record ResourceSummary(string Key, IReadOnlyList<string> Values);
