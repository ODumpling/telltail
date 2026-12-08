using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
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
/// <para>
/// ua-parser gives up on a pattern past its time limit (<see cref="MatchTimeout"/>, which a busy server can reach on an
/// ordinary string) without saying so: that part of the string comes back unknown (Other). So a parse that took at least
/// half the limit (the limit is checked against a clock that can lag by a tick, about 16 ms, so a pattern can give up a
/// little before it) and left the browser, system or device unknown may have run out of time: what it recognized is
/// used, but isn't kept as the string's result. A slow parse that recognized all three is kept like any other, because
/// every part was recognized (ua-parser treats a pattern that gave up as a miss and tries later ones, so a part may
/// still come from a broader pattern than the one that gave up); the patterns' background compilation pauses a parse
/// now and then on a fresh server, with a correct result. Desktop browsers (device Other), crawlers (system Other) and
/// command-line clients never recognize all three, so a slow parse of one is always retried.
/// </para>
/// <para>
/// A string that may have run out of time, or whose parse threw (it parses as nothing), is tried again
/// <see cref="FirstRetryAfter"/> later, on its next sighting after that, then, while it keeps failing, twice as long
/// after each try, up to <see cref="MaxRetryAfter"/>. Meanwhile it parses as its last parse did: what that recognized,
/// or nothing after a throw, so a desktop browser keeps its fields while the server is slow. A string that was only
/// unlucky is read again within seconds, while one that always takes too long (a hostile one) costs one try a minute. Failures
/// are remembered for as many strings as results (<see cref="FailureCacheSize"/>): before retries, a hostile string was
/// kept as a result, so many of them rotating mustn't push each other out and cost a full parse each time instead.
/// </para>
/// <para>
/// One parse of a string runs at a time: callers that ask for it meanwhile wait for its result rather than parse it too
/// (at a first sighting, or a retry, of a string many events carry at once).
/// </para>
/// </remarks>
public sealed partial class UserAgents : IUserAgentParser
{
    /// <summary>How many parsed user agents are kept (least recently used ones go first).</summary>
    public const int CacheSize = 10_000;

    /// <summary>The longest one pattern may take on a string (ua-parser's patterns backtrack).</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>How long a string that failed to parse waits (parsing as its last parse did) before it is first tried again.</summary>
    public static readonly TimeSpan FirstRetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>The longest a string that keeps failing waits (parsing as its last parse did) before it is tried again.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>How many failed strings are remembered (to skip them until they are tried again).</summary>
    internal const int FailureCacheSize = CacheSize;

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
    private readonly Func<ClientInfo, string, UserAgentInfo> _describe;
    private readonly LruCache<string, UserAgentInfo> _cache = new(CacheSize);
    private readonly LruCache<string, Failure> _failed = new(FailureCacheSize);
    private readonly ConcurrentDictionary<string, Lazy<UserAgentInfo>> _parsing = new(StringComparer.Ordinal);
    // Each warning is logged once: one kind firing first mustn't silence the other.
    private int _warnedFailed;
    private int _warnedSlow;

    public UserAgents(ILogger<UserAgents> logger, TimeProvider time)
        : this(logger, time, null)
    {
    }

    /// <param name="logger">Where the first failure is logged.</param>
    /// <param name="time">The clock for retries and for timing a parse.</param>
    /// <param name="parse">The parser (tests swap it); ua-parser's by default.</param>
    /// <param name="matchTimeout">The patterns' time limit, <see cref="MatchTimeout"/> by default (tests give a busy machine longer).</param>
    /// <param name="describe">Turns a parse into the result (tests swap it, to make it throw); <see cref="Describe"/> by default.</param>
    internal UserAgents(
        ILogger<UserAgents> logger,
        TimeProvider time,
        Func<string, ClientInfo>? parse,
        TimeSpan? matchTimeout = null,
        Func<ClientInfo, string, UserAgentInfo>? describe = null)
    {
        _logger = logger;
        _time = time;
        _describe = describe ?? Describe;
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

        if (Waiting(userAgent, out var failure))
        {
            return failure.Value.Fallback;
        }

        // One parse of a string at a time: others asking meanwhile wait for its result.
        var parsing = _parsing.GetOrAdd(userAgent, ua => new Lazy<UserAgentInfo>(() => ParseOnce(ua)));
        try
        {
            return parsing.Value;
        }
        finally
        {
            _parsing.TryRemove(KeyValuePair.Create(userAgent, parsing));
        }
    }

    /// <summary>
    /// How long a string that failed <paramref name="failures"/> times in a row waits before it is tried again:
    /// <see cref="FirstRetryAfter"/>, doubled for each further failure, at most <see cref="MaxRetryAfter"/>.
    /// </summary>
    internal static TimeSpan RetryAfter(int failures) =>
        TimeSpan.FromTicks(Math.Min(MaxRetryAfter.Ticks, FirstRetryAfter.Ticks << Math.Clamp(failures - 1, 0, 16)));

    // Whether the string failed and isn't to be tried again yet (failure: its record, if it has one). Measured as elapsed
    // time, so the wall clock being set back can't stretch the wait.
    private bool Waiting(string userAgent, [NotNullWhen(true)] out Failure? failure)
    {
        failure = _failed.TryGet(userAgent, out var found) ? found : null;
        return failure is { } f && _time.GetElapsedTime(f.FailedAt) < f.Wait;
    }

    private UserAgentInfo ParseOnce(string userAgent)
    {
        // A parse that finished just before this one started has the say (so a late failure can't follow a success).
        if (_cache.TryGet(userAgent, out var cached))
        {
            return cached;
        }

        if (Waiting(userAgent, out var failure))
        {
            return failure.Value.Fallback;
        }

        ClientInfo client;
        bool slow;
        UserAgentInfo info;
        try
        {
            // Compiling the patterns (the first parse) isn't timed.
            var parse = _parse.Value;
            var started = _time.GetTimestamp();
            client = parse(userAgent);
            slow = _time.GetElapsedTime(started) >= _matchTimeout / 2;
            // Inside the try: telling the device type runs a pattern with a time limit of its own.
            info = _describe(client, userAgent);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref _warnedFailed, 1) == 0)
            {
                LogFailed(ex.GetType().Name);
            }

            Failed(userAgent, failure, Nothing, slow: false);
            return Nothing;
        }

        if (slow && !AllRecognized(client))
        {
            // A pattern may have given up on the part it left unknown: what it found is used, until the string is tried
            // again too, but not kept. Logged only when it happens to a string twice in a row: a single slow parse is
            // often a pause (a collection, the patterns' compilation), and the string is read again within seconds.
            if (Failed(userAgent, failure, info, slow: true) >= 2 && Interlocked.Exchange(ref _warnedSlow, 1) == 0)
            {
                LogMayHaveTimedOut(_matchTimeout.TotalMilliseconds);
            }

            return info;
        }

        if (failure is not null)
        {
            _failed.Remove(userAgent);
        }

        _cache.Set(userAgent, info);
        return info;
    }

    // Records a failure (one more than failure's count), when to try again and what to give until then. Returns how many
    // slow and partial parses in a row the string has had (0 after a throw): a throw counts toward the backoff, but not
    // toward that warning.
    private int Failed(string userAgent, Failure? failure, UserAgentInfo fallback, bool slow)
    {
        var failures = (failure?.Count ?? 0) + 1;
        var slowInARow = slow ? (failure?.SlowInARow ?? 0) + 1 : 0;
        _failed.Set(userAgent, new Failure(_time.GetTimestamp(), RetryAfter(failures), failures, slowInARow, fallback));
        return slowInARow;
    }

    // Browser, system and device all recognized, so the parse is kept (a part may still come from a broader pattern than
    // one that gave up: see the remarks).
    private static bool AllRecognized(ClientInfo client) =>
        Known(client.Browser?.Family) is not null && Known(client.OS?.Family) is not null && Known(client.Device?.Family) is not null;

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
    /// Its time limit is fixed (tests can't raise it, unlike <see cref="MatchTimeout"/>): it runs in linear time, in
    /// microseconds on a 1,024-character string, and a timeout is a failure like the parse's own (see the remarks).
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

    [LoggerMessage(LogLevel.Warning, "Parsing a user agent took at least half its {LimitMs} ms limit twice in a row and left its browser, system or device unrecognized, so a pattern may have run out of time (a busy server, or a string made to be slow); what was recognized is used but not cached, and such strings are tried again 5 seconds later, then less often (at most a minute apart)")]
    private partial void LogMayHaveTimedOut(double limitMs);

    /// <summary>
    /// A string that failed to parse <see cref="Count"/> times in a row (the last <see cref="SlowInARow"/> of them slow and
    /// partial, rather than a throw), last at <see cref="FailedAt"/> (a <see cref="TimeProvider.GetTimestamp"/>), not
    /// parsed again until <see cref="Wait"/> has passed; meanwhile it parses as <see cref="Fallback"/> (what its last
    /// parse recognized, or nothing after a throw).
    /// </summary>
    private readonly record struct Failure(long FailedAt, TimeSpan Wait, int Count, int SlowInARow, UserAgentInfo Fallback);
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
