using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;
using TellTail.Core.Traces;

namespace TellTail.Ingest.Errors;

/// <summary>Where an error group's occurrences come from.</summary>
public enum ErrorSource
{
    /// <summary>Events with an exception.</summary>
    Event,

    /// <summary>Spans with status Error.</summary>
    Span,
}

/// <summary>
/// What an error groups by (<see cref="Fingerprint"/>) and how its group reads: <see cref="Title"/> (type and normalized
/// message: what varies, and may be personal, masked as <see cref="ErrorFingerprints.NormalizeMessage"/> does),
/// <see cref="Culprit"/> (for an event the first frame of the application's own code, else the top frame; for a span its
/// name, normalized as <see cref="ErrorFingerprints.NormalizeSpanName"/> does: a group outlives its occurrences).
/// </summary>
public sealed record ErrorSignature(string Fingerprint, ErrorSource Source, string? Type, string Title, string? Culprit);

/// <summary>
/// An exception's text, parsed: its type (if it names one), message and normalized top frames, closest to the throw
/// first; and, when none of those is the application's own code, the first application frames below them
/// (<see cref="CallSite"/>, at most <see cref="ErrorFingerprints.CallSiteFrames"/>; empty otherwise).
/// </summary>
public sealed record ParsedError(string? Type, string Message, IReadOnlyList<string> Frames, IReadOnlyList<string> CallSite);

/// <summary>
/// Error fingerprints: occurrences of the same error get the same <see cref="ErrorSignature.Fingerprint"/> (16 lowercase
/// hex digits), stored with the event or span (<see cref="LogEvent.ErrorGroup"/>, <see cref="Span.ErrorGroup"/>).
/// </summary>
/// <remarks>
/// <para>
/// An event with an exception groups by the exception's type and its top <see cref="TopFrames"/> stack frames, each
/// normalized to module and function: line numbers, columns, addresses, file paths, parameter lists, generic arity and
/// arguments, compiler-generated (async state machine, lambda, closure, local function) names, runtime-generated (proxy,
/// reflection accessor, dynamic method) names and async plumbing frames are dropped. When none of the top frames is the
/// application's own code (an exception thrown inside a library or the runtime), the first <see cref="CallSiteFrames"/>
/// frames of the application's code below them count too, so the same library error from two call sites is two groups.
/// .NET, Java, Python, JavaScript (V8 and Firefox/Safari) and Go stack traces are read; Python's, which list the innermost
/// call last, are reversed. A chained exception groups by its root cause: Java's last <c>Caused by:</c>, .NET's innermost
/// <c>---&gt;</c> inner exception, the first of Python's <c>raise ... from</c> chain; the frames of the exceptions it caused
/// are searched for the application's code after its own. An exception without frames groups by its type and its message
/// with numbers, GUIDs, hex, quoted text, e-mail addresses, file paths and URL paths replaced by placeholders. The event's
/// service doesn't count: the same error in two services is one group.
/// </para>
/// <para>
/// A span with status Error groups by its service, its name (with GUIDs, long hex and numbers masked: span names are meant
/// to be low-cardinality, so a route template or path stays as it is) and the type of its first <c>exception</c> span event,
/// if it has one.
/// </para>
/// <para>
/// Pure and deterministic: a change to how fingerprints are computed splits existing groups, so the inputs are versioned.
/// Bounded: the text read is capped and every pattern runs in time linear in its (capped) input.
/// </para>
/// </remarks>
public static partial class ErrorFingerprints
{
    /// <summary>Hex digits in a fingerprint.</summary>
    public const int FingerprintLength = 16;

    /// <summary>Stack frames (closest to the throw) a fingerprint takes.</summary>
    public const int TopFrames = 5;

    /// <summary>Frames of the application's own code a fingerprint takes when none of the top frames is.</summary>
    public const int CallSiteFrames = 2;

    /// <summary>Longest <see cref="ErrorSignature.Title"/>.</summary>
    public const int MaxTitleLength = 300;

    /// <summary>Longest <see cref="ErrorSignature.Culprit"/>.</summary>
    public const int MaxCulpritLength = 300;

    // How much of an exception's text is read (internal for the tests, which size hostile text to these).
    internal const int MaxTextLength = 64 * 1024;
    internal const int MaxLines = 1000;
    internal const int MaxLineLength = 2000;
    private const int MaxFrameLength = 200;

    // A frame's raw parts (method, function, location) are cut to this before they're normalized.
    internal const int MaxFramePartLength = 2 * MaxFrameLength;

    // How much of a message (an exception.message attribute is a whole message, not a line) or a span name is normalized.
    internal const int MaxMessageLength = MaxLineLength * 4;
    private const int MaxNormalizedMessageLength = 500;

    // Frames read per exception (top ones and the application frames searched below them).
    private const int MaxFrames = 256;

    // `Caused by:` parts of a chain kept, innermost (closest to the root cause) last: the outer ones only wrap it.
    private const int MaxSections = 32;

    // Bumped when the inputs change, so a new scheme never collides with an old one.
    private const string Version = "v1";

    private const string PythonTraceback = "Traceback (most recent call last):";
    private const string PythonGroupTraceback = "Exception Group Traceback (most recent call last):";
    private const string PythonDirectCause = "The above exception was the direct cause of the following exception:";
    private const string JavaCause = "Caused by:";
    private const string DotNetInner = "--->";

    // Frames of these Java packages are the platform's or a library's, not the application's.
    private static readonly string[] JavaLibraryPrefixes =
    [
        "java.", "javax.", "jakarta.", "jdk.", "sun.", "com.sun.", "kotlin.", "kotlinx.", "scala.",
        "org.springframework.", "org.apache.", "org.hibernate.", "io.netty.", "reactor.", "org.eclipse.jetty.", "io.undertow.",
        "org.postgresql.", "com.mysql.", "com.zaxxer.", "com.fasterxml.", "io.grpc.", "okhttp3.",
    ];

    // .NET frames of these namespaces are the runtime's or a library's; read only when no frame says where its source is.
    private static readonly string[] DotNetLibraryPrefixes =
    [
        "System.", "Microsoft.", "Windows.", "Internal.", "Npgsql.", "Newtonsoft.", "Polly.", "Grpc.", "Azure.", "Amazon.",
        "StackExchange.", "MySqlConnector.", "Dapper.", "Serilog.", "NLog.",
    ];

    private enum FrameKind
    {
        DotNet,
        Other,
    }

    // A normalized frame; InApp: the application's own code (else a library's or the runtime's).
    private readonly record struct Frame(string Name, bool InApp, FrameKind Kind = FrameKind.Other);

    // The error a text holds: its (root) type and message, its frames (root cause first, then the frames of the
    // exceptions it caused), and whether it was a chain.
    private sealed record Parsed(string? Type, string Message, List<Frame> Frames, bool Chained);

    /// <summary>Whether <paramref name="value"/> is a fingerprint (16 lowercase hex digits).</summary>
    public static bool IsFingerprint(string? value) =>
        value is { Length: FingerprintLength } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>The event's error signature; null when it has no exception.</summary>
    public static ErrorSignature? Of(LogEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.Exception))
        {
            return null;
        }

        var parsed = Parse(e.Exception, StringAttribute(e.Attributes, "exception.type"), StringAttribute(e.Attributes, "exception.message"));
        var type = parsed.Type ?? "";
        var key = parsed.Frames.Count > 0
            ? string.Join('\n', [Version, "event", type, .. parsed.Frames, .. parsed.CallSite.Select(f => "app:" + f)])
            : string.Join('\n', Version, "event", type, "message:" + NormalizeMessage(parsed.Message));
        var culprit = parsed.CallSite.Count > 0 ? parsed.CallSite[0] : parsed.Frames.Count > 0 ? parsed.Frames[0] : null;
        return new ErrorSignature(
            Hash(key),
            ErrorSource.Event,
            parsed.Type,
            Title(parsed.Type, parsed.Message, fallback: e.Message),
            culprit is null ? null : Cut(culprit, MaxCulpritLength));
    }

    /// <summary>The span's error signature; null unless its status is Error.</summary>
    public static ErrorSignature? Of(Span span)
    {
        if (span.Status != SpanStatuses.Error)
        {
            return null;
        }

        string? type = null, message = null;
        if (span.Events.FirstOrDefault(e => e.Name == "exception") is { } exception)
        {
            type = StringAttribute(exception.Attributes, "exception.type");
            message = StringAttribute(exception.Attributes, "exception.message");
            if ((type is null || message is null) && StringAttribute(exception.Attributes, "exception.stacktrace") is { } stack)
            {
                var parsed = Parse(stack, type, message);
                (type, message) = (parsed.Type, parsed.Message);
            }
        }

        var name = NormalizeSpanName(span.Name);
        var key = string.Join('\n', Version, "span", span.Service ?? "", name, type ?? "");
        var title = type is not null || !string.IsNullOrWhiteSpace(message)
            ? Title(type, message ?? "", fallback: span.StatusMessage)
            : Title(null, span.StatusMessage ?? "", fallback: "Error");
        return new ErrorSignature(Hash(key), ErrorSource.Span, type, title, Cut(name, MaxCulpritLength));
    }

    /// <summary>
    /// <paramref name="events"/> with <see cref="LogEvent.ErrorGroup"/> set from each event's exception (cleared without
    /// one): the same list when no event changes. Never throws for an event: one whose fingerprint can't be worked out is
    /// stored without a group and passed to <paramref name="failed"/>.
    /// </summary>
    public static IReadOnlyList<LogEvent> Assign(IReadOnlyList<LogEvent> events, Action<Exception>? failed = null)
    {
        LogEvent[]? changed = null;
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            var group = Fingerprint(e, Of, failed);
            if (group != e.ErrorGroup)
            {
                changed ??= [.. events];
                changed[i] = e with { ErrorGroup = group };
            }
        }

        return changed ?? events;
    }

    /// <summary><see cref="Assign(IReadOnlyList{LogEvent}, Action{Exception})"/> for spans.</summary>
    public static IReadOnlyList<Span> Assign(IReadOnlyList<Span> spans, Action<Exception>? failed = null)
    {
        Span[]? changed = null;
        for (var i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            var group = Fingerprint(s, Of, failed);
            if (group != s.ErrorGroup)
            {
                changed ??= [.. spans];
                changed[i] = s with { ErrorGroup = group };
            }
        }

        return changed ?? spans;
    }

    // A record's fingerprint, or null (and the failure reported) if working it out threw: a bug here must cost a record its
    // group, never the request that carried it (which a client would retry for good).
    private static string? Fingerprint<T>(T record, Func<T, ErrorSignature?> of, Action<Exception>? failed)
    {
        try
        {
            return of(record)?.Fingerprint;
        }
        catch (Exception ex)
        {
            failed?.Invoke(ex);
            return null;
        }
    }

    /// <summary>
    /// Reads an exception's text: its type and message (from its first line, or a Python traceback's last; of a chain,
    /// the root cause's), its top <see cref="TopFrames"/> normalized frames and its <see cref="ParsedError.CallSite"/>.
    /// <paramref name="typeHint"/> and <paramref name="messageHint"/> (OTLP's <c>exception.type</c> and
    /// <c>exception.message</c>, which describe the outermost exception) win over what the text says, unless the text is
    /// a chain.
    /// </summary>
    public static ParsedError Parse(string text, string? typeHint = null, string? messageHint = null)
    {
        var lines = Lines(text);
        var parsed = lines.Exists(IsPythonTraceback) ? ParsePython(lines) : ParseStack(lines);
        var frames = parsed.Frames;
        if (!frames.Exists(f => f.InApp) && frames.Exists(f => f.Kind == FrameKind.DotNet))
        {
            // No .NET frame says where its source is (a build without symbols): tell by namespace instead.
            for (var i = 0; i < frames.Count; i++)
            {
                if (frames[i].Kind == FrameKind.DotNet)
                {
                    frames[i] = frames[i] with { InApp = !DotNetLibraryPrefixes.Any(p => frames[i].Name.StartsWith(p, StringComparison.Ordinal)) };
                }
            }
        }

        var top = frames.Take(TopFrames).ToList();
        var callSite = top.Exists(f => f.InApp)
            ? []
            : frames.Skip(TopFrames).Where(f => f.InApp).Select(f => f.Name).Distinct(StringComparer.Ordinal).Take(CallSiteFrames).ToList();
        var hints = !parsed.Chained;
        return new ParsedError(
            hints && !string.IsNullOrWhiteSpace(typeHint) ? typeHint.Trim() : parsed.Type,
            hints && !string.IsNullOrWhiteSpace(messageHint) ? messageHint.Trim() : parsed.Message,
            top.ConvertAll(f => f.Name),
            callSite);
    }

    /// <summary>
    /// A message with what varies between occurrences replaced: JWTs, GUIDs, quoted text, e-mail addresses, URL paths, file
    /// paths, Kubernetes pod name suffixes (<c>payments-7d9f8c6b5-x2k4p</c>), hex and numbers become <c>&lt;jwt&gt;</c>,
    /// <c>&lt;guid&gt;</c>, <c>&lt;str&gt;</c>, <c>&lt;email&gt;</c>, <c>&lt;path&gt;</c>, <c>payments-&lt;pod&gt;</c>,
    /// <c>&lt;hex&gt;</c> and <c>&lt;n&gt;</c>; runs of whitespace one space.
    /// </summary>
    public static string NormalizeMessage(string message)
    {
        var text = Cut(message, MaxMessageLength);
        text = JwtPattern().Replace(text, "<jwt>");
        text = GuidPattern().Replace(text, "<guid>");
        text = QuotedPattern().Replace(text, "<str>");
        text = EmailPattern().Replace(text, "<email>");
        text = UrlPattern().Replace(text, m => m.Groups["path"].Length > 0 ? m.Groups["origin"].Value + "/<path>" : m.Value);
        text = UnixPathPattern().Replace(text, "<path>");
        text = WindowsPathPattern().Replace(text, "<path>");
        text = PodPattern().Replace(text, "-<pod>");
        text = HexPattern().Replace(text, "<hex>");
        text = NumberPattern().Replace(text, "<n>");
        text = WhitespacePattern().Replace(text, " ").Trim();
        return Cut(text, MaxNormalizedMessageLength);
    }

    /// <summary>
    /// A span name with GUIDs, hex and numbers replaced (<c>&lt;guid&gt;</c>, <c>&lt;hex&gt;</c>, <c>&lt;n&gt;</c>); runs of
    /// whitespace one space. Unlike <see cref="NormalizeMessage"/>, paths and quoted text stay: span names are meant to be
    /// low-cardinality (<c>GET /api/users/{id}</c>), so two routes are two names.
    /// </summary>
    public static string NormalizeSpanName(string name)
    {
        var text = Cut(name, MaxMessageLength);
        text = GuidPattern().Replace(text, "<guid>");
        text = HexPattern().Replace(text, "<hex>");
        text = NumberPattern().Replace(text, "<n>");
        text = WhitespacePattern().Replace(text, " ").Trim();
        return Cut(text, MaxNormalizedMessageLength);
    }

    /// <summary>
    /// <paramref name="text"/> cut to at most <paramref name="length"/> characters, never between the two halves of a
    /// surrogate pair.
    /// </summary>
    public static string Cut(string text, int length)
    {
        if (text.Length <= length)
        {
            return text;
        }

        return length > 0 && char.IsHighSurrogate(text[length - 1]) ? text[..(length - 1)] : text[..length];
    }

    private static string Hash(string key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
        return Convert.ToHexStringLower(hash[..(FingerprintLength / 2)]);
    }

    // The type and the message's first line, normalized: a group's title outlives its occurrences (retention), so what
    // varies, and may be personal (e-mail addresses, paths, ids, tokens), isn't kept.
    private static string Title(string? type, string message, string? fallback)
    {
        var first = NormalizeMessage(FirstLine(message));
        if (first.Length == 0 && type is null)
        {
            first = NormalizeMessage(FirstLine(fallback ?? ""));
        }

        var title = type is null ? first : first.Length == 0 ? type : $"{type}: {first}";
        return Cut(title.Length == 0 ? "Error" : title, MaxTitleLength);
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.TrimStart();
        var end = trimmed.IndexOfAny(['\r', '\n']);
        return (end < 0 ? trimmed : trimmed[..end]).Trim();
    }

    private static string? StringAttribute(IReadOnlyDictionary<string, JsonElement> attributes, string name) =>
        attributes.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;

    private static List<string> Lines(string text)
    {
        var lines = new List<string>();
        var group = false;
        foreach (var span in Cut(text, MaxTextLength).AsSpan().EnumerateLines())
        {
            if (lines.Count == MaxLines)
            {
                break;
            }

            var line = span.Length > MaxLineLength ? Cut(span.ToString(), MaxLineLength) : span.ToString();
            group |= line.TrimEnd().EndsWith(PythonGroupTraceback, StringComparison.Ordinal);
            lines.Add(line);
        }

        return group ? WithoutGroupMargins(lines) : lines;
    }

    // Python 3.11 exception groups draw their tracebacks in a margin (`  + Exception Group Traceback`, `  | ...`,
    // `  +-+---- 1 ----`): without it, they read as plain tracebacks, the last one a sub-exception's.
    private static List<string> WithoutGroupMargins(List<string> lines)
    {
        var result = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("+-", StringComparison.Ordinal) || trimmed.StartsWith("+=", StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(trimmed.StartsWith("| ", StringComparison.Ordinal) || trimmed.StartsWith("+ ", StringComparison.Ordinal) ? trimmed[2..]
                : trimmed is "|" or "+" ? ""
                : line);
        }

        return result;
    }

    private static bool IsPythonTraceback(string line)
    {
        var trimmed = line.TrimEnd();
        return trimmed == PythonTraceback || trimmed == PythonGroupTraceback;
    }

    // `Unhandled exception. System.X: m` (.NET console), `Exception in thread "main" java.lang.X: m`, `Uncaught TypeError: m`,
    // `Npgsql.PostgresException (0x80004005): 23505: m`.
    private static (string? Type, string Message) ParseHeader(string header)
    {
        header = HeaderPrefixPattern().Replace(header, "");
        var match = HeaderPattern().Match(header);
        return match.Success
            ? (match.Groups["type"].Value, match.Groups["msg"].Value.Trim())
            : (null, header);
    }

    /// <summary>
    /// A stack trace in any of the formats read but Python's: split at Java's <c>Caused by:</c> lines; the root cause is the
    /// last part (with the frames its <c>... N more</c> shares with the one before), or for .NET the innermost
    /// <c>---&gt;</c> inner exception named before the first frame (whose frames .NET lists first). Of a long chain only the
    /// innermost <see cref="MaxSections"/> parts are kept, each with at most <see cref="MaxFrames"/> frames.
    /// </summary>
    private static Parsed ParseStack(List<string> lines)
    {
        var sections = new List<(string Header, List<Frame> Frames, int More)>();
        var header = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";
        var frames = new List<Frame>();
        var more = 0;
        var suppressed = -1;
        var dotNetHeader = new List<string>();
        var chained = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith(JavaCause, StringComparison.Ordinal))
            {
                AddSection(sections, (header, frames, more));
                chained = true;
                (header, frames, more, suppressed) = (line[JavaCause.Length..].Trim(), [], 0, -1);
                continue;
            }

            var indent = line.Length - line.TrimStart().Length;
            if (suppressed >= 0 && indent > suppressed)
            {
                // Inside a Java `Suppressed:` block: not this exception's frames.
                continue;
            }

            suppressed = -1;
            var trimmed = line.TrimStart();
            if (indent > 0 && trimmed.StartsWith("Suppressed:", StringComparison.Ordinal))
            {
                suppressed = indent;
                continue;
            }

            if (MorePattern().Match(line) is { Success: true } omitted)
            {
                more = int.TryParse(omitted.Groups["n"].ValueSpan, out var n) ? Math.Min(n, MaxFrames) : 0;
                continue;
            }

            if (frames.Count < MaxFrames && ReadFrame(lines, i) is { } frame)
            {
                frames.Add(frame);
            }
            else if (!chained && frames.Count == 0)
            {
                dotNetHeader.Add(line);
            }
        }

        AddSection(sections, (header, frames, more));
        if (!chained)
        {
            // .NET: `Outer: m ---> Inner: m` (on one line, or ` ---> Inner: m` on the next).
            var inner = dotNetHeader.LastOrDefault(l => l.Contains(DotNetInner, StringComparison.Ordinal));
            var root = inner is null ? header : inner[(inner.LastIndexOf(DotNetInner, StringComparison.Ordinal) + DotNetInner.Length)..].Trim();
            var (type, message) = ParseHeader(root);
            return new Parsed(type, message, frames, Chained: inner is not null);
        }

        // Each part's whole stack (as part and frame numbers): its own frames and those `... N more` shares with the part
        // before. The root cause's first, then the frames of the parts it caused not already among them.
        var full = new List<List<(int Part, int Frame)>>(sections.Count);
        for (var k = 0; k < sections.Count; k++)
        {
            var whole = Enumerable.Range(0, sections[k].Frames.Count).Select(f => (k, f)).ToList();
            if (sections[k].More > 0 && k > 0)
            {
                whole.AddRange(full[k - 1].TakeLast(sections[k].More));
            }

            full.Add(whole);
        }

        var search = new List<Frame>();
        var taken = new HashSet<(int, int)>();
        for (var k = full.Count - 1; k >= 0 && search.Count < MaxFrames; k--)
        {
            foreach (var (part, frame) in full[k])
            {
                if (taken.Add((part, frame)))
                {
                    search.Add(sections[part].Frames[frame]);
                }
            }
        }

        var (rootType, rootMessage) = ParseHeader(sections[^1].Header);
        return new Parsed(rootType, rootMessage, search, Chained: true);
    }

    // A chain part, dropping the outermost once past MaxSections (the root cause is the last part).
    private static void AddSection(List<(string Header, List<Frame> Frames, int More)> sections, (string Header, List<Frame> Frames, int More) section)
    {
        if (sections.Count == MaxSections)
        {
            sections.RemoveAt(0);
        }

        sections.Add(section);
    }

    // The frame a line is in any of the formats read (Go's on the line before its file), or null.
    private static Frame? ReadFrame(List<string> lines, int i)
    {
        var line = lines[i];
        var trimmed = line.AsSpan().Trim();
        if (trimmed.StartsWith("at ", StringComparison.Ordinal))
        {
            // Java first: its frames are .NET-shaped too, but name a source file (or none) in the parentheses.
            if (trimmed[^1] is ')' or ']' && JavaFramePattern().Match(line) is { Success: true } java)
            {
                return JavaFrame(Cap(java.Groups["method"].Value));
            }

            if (DotNetFramePattern().Match(line) is { Success: true } dotnet)
            {
                var file = dotnet.Groups["file"];
                var inApp = file.Success && !file.ValueSpan.Contains("/_/", StringComparison.Ordinal) && !file.ValueSpan.Contains(@"\_\", StringComparison.Ordinal);
                return DotNetFrame(Cap(dotnet.Groups["method"].Value)) is { } name ? new Frame(name, inApp, FrameKind.DotNet) : null;
            }

            if ((trimmed[^1] == ')' || char.IsAsciiDigit(trimmed[^1])) && V8FramePattern().Match(line) is { Success: true } v8)
            {
                return JsFrame(v8.Groups["fn"].Success ? Cap(v8.Groups["fn"].Value) : null, Cap(v8.Groups["loc"].Success ? v8.Groups["loc"].Value : v8.Groups["bare"].Value));
            }

            return null;
        }

        if (line.StartsWith('\t') && i > 0 && line.Contains(".go:", StringComparison.Ordinal))
        {
            return GoFileLinePattern().IsMatch(line) && GoFunction(lines[i - 1]) is { } fn ? GoFrame(Cap(fn)) : null;
        }

        if (trimmed.Contains('@') && GeckoFramePattern().Match(line) is { Success: true } gecko)
        {
            return JsFrame(Cap(gecko.Groups["fn"].Value), Cap(gecko.Groups["loc"].Value));
        }

        return null;
    }

    private static string Cap(string part) => Cut(part, MaxFramePartLength);

    // A Go function line's function: `main.(*Server).handle(0xc000010000, {...})` without its arguments (the last
    // parenthesized part, if the line ends with one), or `main.handler` as error libraries print it.
    private static string? GoFunction(string line)
    {
        var fn = line;
        if (line.EndsWith(')'))
        {
            var open = line.LastIndexOf('(');
            if (open > 0 && line.AsSpan(open + 1, line.Length - open - 2).IndexOfAny('(', ')') < 0)
            {
                fn = line[..open];
            }
        }

        return GoFunctionPattern().IsMatch(fn) ? fn : null;
    }

    // Python: the last traceback (the exception that ended the program, after any "During handling..." ones), or, when it
    // was raised `from` another, the first of that chain: its frames innermost first, then those of the tracebacks it caused.
    private static Parsed ParsePython(List<string> lines)
    {
        var starts = new List<int>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (IsPythonTraceback(lines[i]))
            {
                starts.Add(i);
            }
        }

        var tracebacks = starts.ConvertAll(start => ParseTraceback(lines, start));
        var root = tracebacks.Count - 1;
        while (root > 0 && Enumerable.Range(tracebacks[root - 1].End, Math.Max(0, starts[root] - tracebacks[root - 1].End))
                   .Any(i => lines[i].Trim() == PythonDirectCause))
        {
            root--;
        }

        var frames = new List<Frame>();
        for (var k = root; k < tracebacks.Count && frames.Count < MaxFrames; k++)
        {
            frames.AddRange(tracebacks[k].Frames);
        }

        return new Parsed(tracebacks[root].Type, tracebacks[root].Message, frames, Chained: root < tracebacks.Count - 1);
    }

    // A traceback's frames, innermost first, its `Type: message` line, and the line after that.
    private static (string? Type, string Message, List<Frame> Frames, int End) ParseTraceback(List<string> lines, int start)
    {
        var frames = new List<Frame>();
        var i = start + 1;
        for (; i < lines.Count; i++)
        {
            var line = lines[i];
            if (PythonFramePattern().Match(line) is { Success: true } match)
            {
                if (frames.Count < MaxFrames)
                {
                    frames.Add(PythonFrame(Cap(match.Groups["file"].Value), Cap(match.Groups["fn"].Value)));
                }
            }
            else if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                break;
            }
        }

        var header = i < lines.Count ? lines[i].Trim() : "";
        var (type, message) = ParseHeader(header);
        frames.Reverse();
        return (type, message, frames, Math.Min(i + 1, lines.Count));
    }

    // .NET: `Ns.Type.<Method>d__4.MoveNext()`, `Ns.Type.<>c__DisplayClass5_0.<Method>b__0(Order o)`, `List`1.ForEach(Action`1)`,
    // `lambda_method12(Closure, Object)`.
    private static string? DotNetFrame(string method)
    {
        if (DotNetNoisePattern().IsMatch(method))
        {
            return null;
        }

        var name = Parameters(method);
        name = AsyncStateMachinePattern().Replace(name, "$1");
        name = LocalFunctionPattern().Replace(name, "$1.$2");
        name = LambdaPattern().Replace(name, "$1.lambda");
        name = DisplayClassPattern().Replace(name, "");
        name = GenericArityPattern().Replace(name, "");
        name = DotNetDynamicMethodPattern().Replace(name, "lambda_method");
        return Clean(WithoutBrackets(name));
    }

    // Java: `java.base/java.util.ArrayList.forEach`, `Foo$$Lambda$14/0x0000000800c03000.accept`, `Foo.lambda$main$0`, `Foo$1.run`,
    // `jdk.proxy2.$Proxy143.save`, `GeneratedMethodAccessor12.invoke`, `Foo$HibernateProxy$Ab12Cd.getName`.
    private static Frame? JavaFrame(string method)
    {
        var name = JavaModulePattern().Replace(method, "");
        name = JavaLambdaClassPattern().Replace(name, "$$$$Lambda");
        name = JavaLambdaMethodPattern().Replace(name, "lambda$$$1");
        name = JavaGeneratedPattern().Replace(name, "$$$$$1");
        name = JavaProxyClassPattern().Replace(name, "$$$1");
        name = JavaNumberedGeneratedPattern().Replace(name, "$1");
        name = JavaAnonymousPattern().Replace(name, "$$");
        return Clean(name) is { } clean ? new Frame(clean, !JavaLibraryPrefixes.Any(p => clean.StartsWith(p, StringComparison.Ordinal))) : null;
    }

    // JavaScript: the function (without `async `, `new `, `[as alias]`), else the file's module (`<anonymous>` there).
    // Node's own modules, `node_modules` and frames without a script (`index 0` of Promise.all) are libraries'.
    private static Frame? JsFrame(string? fn, string location)
    {
        if (location.StartsWith("node:internal", StringComparison.Ordinal) || location == "<anonymous>" && fn is null)
        {
            return null;
        }

        var module = JsModule(location);
        if (fn is not null)
        {
            fn = JsKeywordPattern().Replace(WithoutJsAliases(fn), "").Trim();
        }

        var name = string.IsNullOrEmpty(fn) ? "<anonymous>" : fn;
        var inApp = module is not null
            && !location.StartsWith("node:", StringComparison.Ordinal)
            && !location.Contains("/node_modules/", StringComparison.Ordinal)
            && !location.Contains(@"\node_modules\", StringComparison.Ordinal);
        return Clean(module is null ? name : $"{module}:{name}") is { } clean ? new Frame(clean, inApp) : null;
    }

    // A JavaScript function without its `[as alias]` parts (internal for the tests, which time it on its own).
    internal static string WithoutJsAliases(string fn) => JsAliasPattern().Replace(fn, "");

    // A script's module: its file name without directories, query, line, column, extension or bundler hashes.
    private static string? JsModule(string location)
    {
        var path = WithoutLineColumn(location.Trim());
        if (path.IndexOfAny(['/', '\\', '.']) < 0)
        {
            // Not a script (`index 0` of Promise.all, `native`).
            return null;
        }

        var query = path.IndexOfAny(['?', '#']);
        if (query >= 0)
        {
            path = path[..query];
        }

        var file = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        file = JsExtensionPattern().Replace(file, "");
        file = WithoutBundleHashes(file);
        return file.Length == 0 ? null : file;
    }

    // `file.js:12:5` without its line and column (at most two trailing `:digits`).
    private static string WithoutLineColumn(string location)
    {
        for (var n = 0; n < 2; n++)
        {
            var colon = location.LastIndexOf(':');
            if (colon < 0 || colon == location.Length - 1 || location.AsSpan(colon + 1).ContainsAnyExceptInRange('0', '9'))
            {
                break;
            }

            location = location[..colon];
        }

        return location;
    }

    // Bundler hashes: dot-separated ones anywhere after the name (`main.3f2a1b9c.chunk` -> `main.chunk`), and a dashed one at
    // the end (`index-DiwrgTda`, `index-B-x2_9Qz`, `chunk-4KQ7ZT2M`, `cart-3f2a1b9c` -> `index`, `chunk`, `cart`).
    private static string WithoutBundleHashes(string file)
    {
        var parts = file.Split('.');
        if (parts.Length > 1)
        {
            file = string.Join('.', parts.Where((part, i) => i == 0 || !IsHexHash(part) && !IsBundleHash(part)));
        }

        // An 8-character hash may itself hold a `-`, so it's the last 8 characters after a `-`, or the last `-` part.
        if (file.Length > 9 && file[^9] == '-' && IsBundleHash(file[^8..]))
        {
            return file[..^9];
        }

        var dash = file.LastIndexOf('-');
        return dash > 0 && (IsHexHash(file[(dash + 1)..]) || IsBundleHash(file[(dash + 1)..])) ? file[..dash] : file;
    }

    // A hex content hash: at least 6 hex digits with a digit among them, or 12 or more.
    private static bool IsHexHash(string part) =>
        part.Length >= 6 && part.All(char.IsAsciiHexDigit) && (part.Length >= 12 || part.Any(char.IsAsciiDigit));

    // An 8-character bundler hash (base64url, base32): with a digit, `_` or `-`, or upper-case letters; never a
    // lower-case word (`settings`).
    private static bool IsBundleHash(string part) =>
        part.Length == 8
        && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
        && part[0] != '-' && part[^1] != '-'
        && (part.Any(c => char.IsAsciiDigit(c) || c is '_' or '-') || part.Any(char.IsAsciiLetterUpper));

    // Go: `main.(*Server).handle`, `main.main.func1`, `pkg.Map[...]`; the runtime's own panic frames are dropped. A standard
    // library package (no dot in its first path element, not `main`) is a library's.
    private static Frame? GoFrame(string fn)
    {
        if (fn.StartsWith("runtime.", StringComparison.Ordinal) || fn.StartsWith("runtime/debug.", StringComparison.Ordinal) || fn == "panic")
        {
            return null;
        }

        var name = GoClosurePattern().Replace(fn, ".func");
        var slash = fn.LastIndexOf('/');
        var dot = fn.IndexOf('.', slash + 1);
        var package = dot < 0 ? fn : fn[..dot];
        var first = package.Split('/')[0];
        var inApp = package == "main" || first.Contains('.', StringComparison.Ordinal);
        return Clean(WithoutBrackets(name)) is { } clean ? new Frame(clean, inApp) : null;
    }

    // Generic arguments (`Foo[T]`, `Map[...]`), innermost first.
    private static string WithoutBrackets(string name)
    {
        for (var i = 0; i < 4 && name.Contains('['); i++)
        {
            name = BracketsPattern().Replace(name, "");
        }

        return name;
    }

    // Python: the module (the file's folder and name, without the extension) and the function. Installed packages
    // (`site-packages`, `dist-packages`) and the standard library are libraries'.
    private static Frame PythonFrame(string file, string fn)
    {
        var path = file.Replace('\\', '/');
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stem = parts.Length == 0 ? file : Path.GetFileNameWithoutExtension(parts[^1]);
        var module = parts.Length >= 2 && stem == "__init__" ? parts[^2]
            : parts.Length >= 2 ? $"{parts[^2]}.{stem}"
            : stem;
        var inApp = !file.StartsWith('<')
            && !path.Contains("/site-packages/", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("/dist-packages/", StringComparison.OrdinalIgnoreCase)
            && !PythonStandardLibraryPattern().IsMatch(path);
        return new Frame(Clean($"{module}.{fn.Trim()}") ?? fn, inApp);
    }

    private static string Parameters(string method)
    {
        var open = method.IndexOf('(', StringComparison.Ordinal);
        return open < 0 ? method : method[..open];
    }

    // Addresses and long hex runs (generated class names) go; whitespace is trimmed.
    private static string? Clean(string frame)
    {
        var name = AddressPattern().Replace(frame, "");
        name = WhitespacePattern().Replace(name, " ").Trim();
        return name.Length == 0 ? null : name;
    }

    // Every pattern below runs in time linear in its input: anchored, or with each repeat stopping at a character the
    // next part needs (no nested or adjacent repeats over the same characters).
    [GeneratedRegex(@"^(?:Unhandled [Ee]xception\.?\s*|Exception in thread ""[^""]*""\s*|Uncaught\s+(?:\(in promise\)\s*)?)")]
    private static partial Regex HeaderPrefixPattern();

    // A type is one word (dots, `+`, `$`, generic arity allowed) before a colon, or the whole line; .NET may put an
    // HRESULT or error code in parentheses after it.
    [GeneratedRegex(@"^(?<type>[\p{L}_$][\p{L}\p{N}_$.+`<>\[\],-]*)(?:\s*\((?:0x[0-9A-Fa-f]+|-?\d+)\))?(?:\s*:\s*(?<msg>.*))?$")]
    private static partial Regex HeaderPattern();

    [GeneratedRegex(@"^\s*\.\.\. (?<n>\d{1,6}) (?:more|common frames omitted)\s*$")]
    private static partial Regex MorePattern();

    [GeneratedRegex(@"^\s+at (?<method>(?>[^\s(\[]+)(?>\[[^\]]*\])?\([^)]*\))(?: in (?<file>.*))?$")]
    private static partial Regex DotNetFramePattern();

    [GeneratedRegex(@"^\s*at (?<method>[\w$./@<>-]+)\((?:[\w$.-]+\.(?:java|kt|scala|groovy|clj)(?::\d+)?|Native Method|Unknown Source(?::\d+)?)\)(?: ~?\[[^\]]*\])?$")]
    private static partial Regex JavaFramePattern();

    [GeneratedRegex(@"^\s*at (?:(?<fn>[^()]+) \((?<loc>[^()]*)\)|(?<bare>[^\s()]+:\d+:\d+))$")]
    private static partial Regex V8FramePattern();

    [GeneratedRegex(@"^(?<fn>[^@\s]*)@(?<loc>\S+:\d+:\d+)$")]
    private static partial Regex GeckoFramePattern();

    // A Go function name, its arguments taken off (`GoFunction`).
    [GeneratedRegex(@"^[\p{L}_][\w./*()\[\]{}$~%-]*$")]
    private static partial Regex GoFunctionPattern();

    [GeneratedRegex(@"^\t\S.*\.go:\d+(?: \+0x[0-9a-f]+)?$")]
    private static partial Regex GoFileLinePattern();

    [GeneratedRegex(@"^\s*File ""(?<file>[^""]+)"", line \d+, in (?<fn>.+)$")]
    private static partial Regex PythonFramePattern();

    [GeneratedRegex(@"/lib/python\d|/python\d+/lib/|^/usr/lib/python|/lib/pypy", RegexOptions.IgnoreCase)]
    private static partial Regex PythonStandardLibraryPattern();

    [GeneratedRegex(@"^System\.Runtime\.(?:CompilerServices|ExceptionServices)\.|^System\.Threading\.(?:ExecutionContext|Tasks\.Task\.|Tasks\.Task`\d+\.)")]
    private static partial Regex DotNetNoisePattern();

    [GeneratedRegex(@"<([^<>]+)>d__\d+\.MoveNext")]
    private static partial Regex AsyncStateMachinePattern();

    [GeneratedRegex(@"<([^<>]+)>g__([^|<>]+)\|[\d_]+")]
    private static partial Regex LocalFunctionPattern();

    [GeneratedRegex(@"<([^<>]+)>b__[\d_]+")]
    private static partial Regex LambdaPattern();

    [GeneratedRegex(@"[.+]?<>c(?:__DisplayClass[\d_]+)?(?=[.+])")]
    private static partial Regex DisplayClassPattern();

    [GeneratedRegex(@"`\d+")]
    private static partial Regex GenericArityPattern();

    // Expression-tree compiled methods: `lambda_method12`, numbered per process.
    [GeneratedRegex(@"\blambda_method\d+")]
    private static partial Regex DotNetDynamicMethodPattern();

    [GeneratedRegex(@"\[[^\[\]]*\]")]
    private static partial Regex BracketsPattern();

    [GeneratedRegex(@"^[\w.-]+(?:@[\w.-]+)?//?")]
    private static partial Regex JavaModulePattern();

    [GeneratedRegex(@"\$\$Lambda(?:\$\d+)?(?:/0x[0-9a-fA-F]+)?(?:/\d+)?")]
    private static partial Regex JavaLambdaClassPattern();

    [GeneratedRegex(@"lambda\$([\w]+)\$\d+")]
    private static partial Regex JavaLambdaMethodPattern();

    [GeneratedRegex(@"\$\$(EnhancerBy\w+|FastClassBy\w+|SpringCGLIB)\$\$[0-9a-fA-F]+(?:_\d+)?")]
    private static partial Regex JavaGeneratedPattern();

    // Runtime proxies: `Foo$HibernateProxy$Ab12Cd`, `Foo$ByteBuddy$Ab12`, `Foo$MockitoMock$123`.
    [GeneratedRegex(@"\$(HibernateProxy|ByteBuddy|MockitoMock)\$[0-9A-Za-z_]+")]
    private static partial Regex JavaProxyClassPattern();

    // Numbered per process: `jdk.proxy2.$Proxy143`, `com.sun.proxy.$Proxy12`, `GeneratedMethodAccessor12`.
    [GeneratedRegex(@"(\bjdk\.proxy|\$Proxy|\bGenerated(?:Serialization)?(?:Method|Constructor)Accessor)\d+")]
    private static partial Regex JavaNumberedGeneratedPattern();

    [GeneratedRegex(@"\$\d+(?=[.$]|$)")]
    private static partial Regex JavaAnonymousPattern();

    [GeneratedRegex(@"\[as [^\[\]]*\]")]
    private static partial Regex JsAliasPattern();

    [GeneratedRegex(@"^(?:async\s+|new\s+)+")]
    private static partial Regex JsKeywordPattern();

    [GeneratedRegex(@"\.(?:m?js|cjs|ts|tsx|jsx|mts|cts)$")]
    private static partial Regex JsExtensionPattern();

    [GeneratedRegex(@"\.func\d+(?:\.\d+)*")]
    private static partial Regex GoClosurePattern();

    [GeneratedRegex(@"\+?0x[0-9a-fA-F]+|(?<=[^0-9A-Za-z])[0-9a-f]{12,}(?=[^0-9A-Za-z]|$)")]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    // A JWT: three base64url parts, the first (the header, a JSON object) starting `eyJ`; only at the start of a run of
    // token characters, so each run is read once.
    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])eyJ(?>[A-Za-z0-9_-]{1,8000})\.(?>[A-Za-z0-9_-]{1,8000})\.(?>[A-Za-z0-9_-]{0,8000})")]
    private static partial Regex JwtPattern();

    // A Kubernetes Deployment's pod name after its deployment: `-<pod-template-hash>-<suffix>`, both in the alphabet
    // Kubernetes generates them from (no vowels, no 0, 1 or 3), with a digit among them.
    [GeneratedRegex(@"(?<=[a-z0-9])-(?=[bcdfghjklmnpqrstvwxz2456789-]{0,16}[2456789])[bcdfghjklmnpqrstvwxz2456789]{6,10}-[bcdfghjklmnpqrstvwxz2456789]{5}(?![A-Za-z0-9_-])")]
    private static partial Regex PodPattern();

    [GeneratedRegex(@"'[^'\r\n]{0,500}'|""[^""\r\n]{0,500}""|`[^`\r\n]{0,500}`|‘[^‘’\r\n]{0,500}’|“[^“”\r\n]{0,500}”")]
    private static partial Regex QuotedPattern();

    [GeneratedRegex(@"(?<![\w.+-])[\w.+-]{1,64}@[\w-]{1,63}(?:\.[\w-]{1,63}){1,8}")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<origin>\b[A-Za-z][A-Za-z0-9+.-]{0,15}://[^/\s?#'""<>]{1,255})(?<path>[/?#][^\s'""<>]*)?")]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"(?<![\w/:.<>~-])(?:~|\.{1,2})?(?:/[\w.@~+-]+){2,}/?")]
    private static partial Regex UnixPathPattern();

    [GeneratedRegex(@"(?<![\w])[A-Za-z]:\\(?:[^\\\s'""<>]+\\)*[^\\\s'""<>]*")]
    private static partial Regex WindowsPathPattern();

    [GeneratedRegex(@"\b0[xX][0-9a-fA-F]+\b|\b(?=[0-9a-fA-F]*\d)(?=[0-9a-fA-F]*[a-fA-F])[0-9a-fA-F]{8,}\b")]
    private static partial Regex HexPattern();

    [GeneratedRegex(@"\d+(?:[.,]\d+)*")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();
}
