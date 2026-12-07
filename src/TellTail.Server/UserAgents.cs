using System.Text.RegularExpressions;
using TellTail.Ingest.Pipelines;
using UAParser;
using UAParser.Objects;

namespace TellTail.Server;

/// <summary>
/// Parses user agent strings for <c>useragent</c> processors with ua-parser's patterns (the UAParser.Core package), keeping
/// the last <see cref="CacheSize"/> results: user agents repeat heavily, so most events cost a dictionary lookup. The
/// patterns are compiled on first use. Never throws: a string that takes too long (a pattern's time limit, which a busy
/// server can hit on an ordinary string), or fails, parses as nothing, and is tried again after
/// <see cref="FailureRetryInterval"/>, not kept as nothing.
/// </summary>
public sealed partial class UserAgents : IUserAgentParser
{
    /// <summary>How many parsed user agents are kept (least recently used ones go first).</summary>
    public const int CacheSize = 10_000;

    /// <summary>How long a string that failed to parse parses as nothing before it is tried again.</summary>
    public static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(1);

    /// <summary>How many failed strings are remembered (to skip them until they are tried again).</summary>
    private const int FailureCacheSize = 1000;

    /// <summary>The longest one pattern may take on a string (ua-parser's patterns backtrack).</summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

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
    private readonly Func<string, ClientInfo> _parse;
    private readonly LruCache<string, UserAgentInfo> _cache = new(CacheSize);
    private readonly LruCache<string, DateTimeOffset> _failed = new(FailureCacheSize);
    private int _warned;

    public UserAgents(ILogger<UserAgents> logger, TimeProvider time)
        : this(logger, time, null)
    {
    }

    /// <param name="parse">The parser (tests swap it); ua-parser's by default.</param>
    internal UserAgents(ILogger<UserAgents> logger, TimeProvider time, Func<string, ClientInfo>? parse)
    {
        _logger = logger;
        _time = time;
        if (parse is null)
        {
            var parser = new Lazy<Parser>(() => Parser.GetDefault(new ParserOptions { MatchTimeOut = MatchTimeout }, null));
            parse = userAgent => parser.Value.Parse(userAgent, false);
        }

        _parse = parse;
    }

    public UserAgentInfo? Parse(string userAgent)
    {
        if (_cache.TryGet(userAgent, out var cached))
        {
            return cached;
        }

        if (_failed.TryGet(userAgent, out var retryAt) && _time.GetUtcNow() < retryAt)
        {
            return Nothing;
        }

        UserAgentInfo info;
        try
        {
            info = Describe(_parse(userAgent), userAgent);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A pattern that took too long on this string (or failed): it parses as nothing for a while, then is tried again.
            if (Interlocked.Exchange(ref _warned, 1) == 0)
            {
                LogFailed(ex.GetType().Name);
            }

            _failed.Set(userAgent, _time.GetUtcNow() + FailureRetryInterval);
            return Nothing;
        }

        _cache.Set(userAgent, info);
        return info;
    }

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

    [LoggerMessage(LogLevel.Warning, "Parsing a user agent failed ({ExceptionType}), so it parsed as nothing; such strings are tried again a minute later")]
    private partial void LogFailed(string exceptionType);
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
