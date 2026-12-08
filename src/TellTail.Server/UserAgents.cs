using System.Text.RegularExpressions;
using TellTail.Ingest.Pipelines;
using UAParser;
using UAParser.Objects;

namespace TellTail.Server;

/// <summary>
/// Parses user agent strings for <c>useragent</c> processors with ua-parser's patterns (the UAParser.Core package), keeping
/// the last <see cref="CacheSize"/> results: user agents repeat heavily, so most events cost a dictionary lookup. The
/// patterns are compiled on first use. Never throws.
/// </summary>
/// <remarks>
/// ua-parser gives up on a pattern past its time limit (<see cref="MatchTimeout"/>, which a busy server can reach on an
/// ordinary string) without saying so: the string comes back partly or wholly unknown. So a parse that took at least
/// half the limit counts as failed, as one that throws does (the limit is checked against a clock that can lag by a
/// tick, about 16 ms, so a pattern can give up a little before the limit). A failed string parses as nothing and isn't
/// kept: it is tried again <see cref="FirstRetryAfter"/> later, then, while it keeps failing, twice as long after each
/// try, up to <see cref="MaxRetryAfter"/>. A string that was only unlucky is read again within seconds, while one that
/// always takes too long (a hostile one) costs one try a minute.
/// </remarks>
public sealed partial class UserAgents : IUserAgentParser
{
    /// <summary>How many parsed user agents are kept (least recently used ones go first).</summary>
    public const int CacheSize = 10_000;

    /// <summary>The longest one pattern may take on a string (ua-parser's patterns backtrack).</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>How long a string that failed to parse parses as nothing before it is first tried again.</summary>
    public static readonly TimeSpan FirstRetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>The longest a string that keeps failing parses as nothing before it is tried again.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>How many failed strings are remembered (to skip them until they are tried again).</summary>
    private const int FailureCacheSize = 1000;

    private static readonly UserAgentInfo Nothing = new();

    private static readonly HashSet<string> DesktopSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mac OS X", "macOS", "Linux", "Ubuntu", "Debian", "Fedora", "Red Hat", "SUSE", "openSUSE", "Mint", "Arch Linux", "Gentoo",
        "Chrome OS", "ChromeOS", "FreeBSD", "OpenBSD", "NetBSD", "Solaris",
    };

    private static readonly HashSet<string> MobileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "iOS", "Android", "Windows Phone", "BlackBerry OS", "Symbian OS", "KaiOS", "Tizen", "HarmonyOS", "Sailfish",
    };

    /// <summary>What televisions and streaming sticks put in their user agents (Samsung Tizen, LG webOS, Fire TV, ...).</summary>
    private static readonly string[] TvMarks =
    [
        "SMART-TV", "SmartTV", "Smart TV", "Web0S", "webOS.TV", "NetCast", "HbbTV", "BRAVIA", "GoogleTV", "Google TV", "Android TV", "AndroidTV",
        "AppleTV", "Apple TV", "tvOS", "Roku", "CrKey",
    ];

    private readonly ILogger<UserAgents> _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _matchTimeout;
    private readonly Lazy<Func<string, ClientInfo>> _parse;
    private readonly LruCache<string, UserAgentInfo> _cache = new(CacheSize);
    private readonly LruCache<string, Failure> _failed = new(FailureCacheSize);
    private int _warned;

    public UserAgents(ILogger<UserAgents> logger, TimeProvider time)
        : this(logger, time, null)
    {
    }

    /// <param name="logger">Where the first failure is logged.</param>
    /// <param name="time">The clock for retries and for timing a parse.</param>
    /// <param name="parse">The parser (tests swap it); ua-parser's by default.</param>
    /// <param name="matchTimeout">The patterns' time limit, <see cref="MatchTimeout"/> by default (tests give a busy machine longer).</param>
    internal UserAgents(ILogger<UserAgents> logger, TimeProvider time, Func<string, ClientInfo>? parse, TimeSpan? matchTimeout = null)
    {
        _logger = logger;
        _time = time;
        var limit = _matchTimeout = matchTimeout ?? MatchTimeout;
        _parse = parse is null
            ? new Lazy<Func<string, ClientInfo>>(() =>
            {
                var parser = Parser.GetDefault(new ParserOptions { MatchTimeOut = limit }, null);
                return userAgent => parser.Parse(userAgent, false);
            })
            : new Lazy<Func<string, ClientInfo>>(() => parse);
    }

    public UserAgentInfo? Parse(string userAgent)
    {
        if (_cache.TryGet(userAgent, out var cached))
        {
            return cached;
        }

        var failed = _failed.TryGet(userAgent, out var failure);
        if (failed && _time.GetUtcNow() < failure.RetryAt)
        {
            return Nothing;
        }

        // Compiling the patterns (the first parse) isn't timed.
        var parse = _parse.Value;
        string? problem = null;
        var info = Nothing;
        try
        {
            var started = _time.GetTimestamp();
            var client = parse(userAgent);
            if (_time.GetElapsedTime(started) >= _matchTimeout / 2)
            {
                // A pattern may have given up: what came back can't be trusted.
                problem = "it took too long";
            }
            else
            {
                info = Describe(client, userAgent);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problem = ex.GetType().Name;
        }

        if (problem is not null)
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0)
            {
                LogFailed(problem);
            }

            var failures = failed ? failure.Count + 1 : 1;
            _failed.Set(userAgent, new Failure(_time.GetUtcNow() + RetryAfter(failures), failures));
            return Nothing;
        }

        if (failed)
        {
            _failed.Remove(userAgent);
        }

        _cache.Set(userAgent, info);
        return info;
    }

    /// <summary>
    /// How long a string that failed <paramref name="failures"/> times in a row parses as nothing: <see cref="FirstRetryAfter"/>,
    /// doubled for each further failure, at most <see cref="MaxRetryAfter"/>.
    /// </summary>
    internal static TimeSpan RetryAfter(int failures) =>
        TimeSpan.FromTicks(Math.Min(MaxRetryAfter.Ticks, FirstRetryAfter.Ticks << Math.Clamp(failures - 1, 0, 16)));

    private static UserAgentInfo Describe(ClientInfo client, string userAgent)
    {
        var browser = Known(client.Browser?.Family);
        var os = Known(client.OS?.Family);
        var device = client.Device;
        // The regexes name devices they can't place Generic, Generic_Android_Tablet, ...: no brand at all.
        var brand = Known(device?.Brand) is { } named && !named.StartsWith("Generic", StringComparison.OrdinalIgnoreCase) ? named : null;
        var model = Known(device?.Model);
        // Reduced Android user agents (Chrome 110 on) say "Android 10; K" for every device: K isn't a model.
        if (model == "K" && string.Equals(os, "Android", StringComparison.OrdinalIgnoreCase))
        {
            model = null;
        }

        return new UserAgentInfo(
            browser,
            browser is null ? null : Version(client.Browser!.Major, client.Browser.Minor, client.Browser.Patch),
            os,
            os is null ? null : Version(client.OS!.Major, client.OS.Minor, client.OS.Patch, client.OS.PatchMinor),
            DeviceType(device, os, userAgent),
            device?.IsSpider == true ? null : brand,
            device?.IsSpider == true ? null : model);
    }

    /// <summary>
    /// <c>bot</c> for crawlers; <c>tv</c> for televisions and streaming sticks (smart TVs, Fire TV, Apple TV, ...);
    /// <c>tablet</c>, <c>mobile</c> or <c>desktop</c> from the device and system (an Android device without <c>Mobile</c>
    /// is a tablet, as Android browsers write it); null when it can't be told.
    /// </summary>
    private static string? DeviceType(Device? device, string? os, string userAgent)
    {
        if (device?.IsSpider == true)
        {
            return "bot";
        }

        if (IsTv(device, userAgent))
        {
            return "tv";
        }

        var family = device?.Family ?? "";
        if (family.Contains("iPad", StringComparison.OrdinalIgnoreCase) || family.Contains("Tablet", StringComparison.OrdinalIgnoreCase)
            || userAgent.Contains("Tablet", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(os, "Android", StringComparison.OrdinalIgnoreCase) && !userAgent.Contains("Mobile", StringComparison.Ordinal)))
        {
            return "tablet";
        }

        if ((os is not null && MobileSystems.Contains(os)) || userAgent.Contains("Mobi", StringComparison.Ordinal))
        {
            return "mobile";
        }

        return os is not null && (DesktopSystems.Contains(os) || os.StartsWith("Windows", StringComparison.OrdinalIgnoreCase)) ? "desktop" : null;
    }

    /// <summary>A television or streaming stick: one of <see cref="TvMarks"/>, Tizen with <c>TV</c> (Samsung), or a Fire TV model (<c>AFT…</c>).</summary>
    private static bool IsTv(Device? device, string userAgent)
    {
        foreach (var mark in TvMarks)
        {
            if (userAgent.Contains(mark, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return (userAgent.Contains("Tizen", StringComparison.OrdinalIgnoreCase) && userAgent.Contains("TV", StringComparison.Ordinal))
            || (device?.Model?.StartsWith("AFT", StringComparison.Ordinal) ?? false)
            || FireTvModel().IsMatch(userAgent);
    }

    /// <summary>
    /// A Fire TV model in the device part (in parentheses): a word of its own, AFT and upper-case letters or digits
    /// (<c>; AFTMM Build/</c>), wherever it is (not only where <c>aft</c> first appears, as in <c>Minecraft/1.0 (...; AFTKA)</c>).
    /// </summary>
    [GeneratedRegex(@"\([^()]*\bAFT[A-Z0-9]+\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex FireTvModel();

    private static string? Known(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value, Parser.Other, StringComparison.Ordinal) ? null : value.Trim();

    /// <summary>The version's parts, up to the first missing one (<c>17.5</c>, <c>131.0.6778</c>), or null.</summary>
    private static string? Version(params string?[] parts)
    {
        var known = parts.TakeWhile(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return known.Count == 0 ? null : string.Join('.', known);
    }

    [LoggerMessage(LogLevel.Warning, "Parsing a user agent failed ({Problem}), so it parsed as nothing; such strings are tried again 5 seconds later, then less often (at most a minute apart) while they keep failing")]
    private partial void LogFailed(string problem);

    /// <summary>A string that failed to parse <see cref="Count"/> times in a row, skipped until <see cref="RetryAt"/>.</summary>
    private readonly record struct Failure(DateTimeOffset RetryAt, int Count);
}

/// <summary>
/// A thread-safe cache of at most <c>capacity</c> entries; the least recently used one goes first. One lock guards it:
/// held only for a dictionary lookup and a list move, it hasn't shown up as contention (a sharded or lock-free cache could
/// replace it if it does).
/// </summary>
internal sealed class LruCache<TKey, TValue>(int capacity)
    where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _entries = new(capacity);
    private readonly LinkedList<(TKey Key, TValue Value)> _order = new();
    private readonly Lock _lock = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public void Remove(TKey key)
    {
        lock (_lock)
        {
            if (_entries.Remove(key, out var node))
            {
                _order.Remove(node);
            }
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _order.Remove(node);
            }
            else if (_entries.Count >= capacity && _order.Last is { } last)
            {
                _order.RemoveLast();
                _entries.Remove(last.Value.Key);
            }

            node = _order.AddFirst((key, value));
            _entries[key] = node;
        }
    }
}
