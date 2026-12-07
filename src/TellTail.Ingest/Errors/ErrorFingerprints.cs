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
/// What an error groups by (<see cref="Fingerprint"/>) and how its group reads: <see cref="Title"/> (type and message),
/// <see cref="Culprit"/> (the top frame for an event, the span name for a span).
/// </summary>
public sealed record ErrorSignature(string Fingerprint, ErrorSource Source, string? Type, string Title, string? Culprit);

/// <summary>An exception's text, parsed: its type (if it names one), message and normalized top frames, closest to the throw first.</summary>
public sealed record ParsedError(string? Type, string Message, IReadOnlyList<string> Frames);

/// <summary>
/// Error fingerprints: occurrences of the same error get the same <see cref="ErrorSignature.Fingerprint"/> (16 lowercase
/// hex digits), stored with the event or span (<see cref="LogEvent.ErrorGroup"/>, <see cref="Span.ErrorGroup"/>).
/// </summary>
/// <remarks>
/// <para>
/// An event with an exception groups by the exception's type and its top <see cref="TopFrames"/> stack frames, each
/// normalized to module and function: line numbers, columns, addresses, file paths, parameter lists, generic arity and
/// arguments, compiler-generated (async state machine, lambda, closure, local function) names and async plumbing frames
/// are dropped. .NET, Java, Python, JavaScript (V8 and Firefox/Safari) and Go stack traces are read; Python's, which list
/// the innermost call last, are reversed. An exception without frames groups by its type and its message with numbers,
/// GUIDs, hex and quoted text replaced by placeholders. The event's service doesn't count: the same error in two services
/// is one group.
/// </para>
/// <para>
/// A span with status Error groups by its service, its name (normalized as a message is) and the type of its first
/// <c>exception</c> span event, if it has one.
/// </para>
/// Pure and deterministic: a change to how fingerprints are computed splits existing groups, so the inputs are versioned.
/// </remarks>
public static partial class ErrorFingerprints
{
    /// <summary>Hex digits in a fingerprint.</summary>
    public const int FingerprintLength = 16;

    /// <summary>Stack frames (closest to the throw) a fingerprint takes.</summary>
    public const int TopFrames = 5;

    /// <summary>Longest <see cref="ErrorSignature.Title"/>.</summary>
    public const int MaxTitleLength = 300;

    /// <summary>Longest <see cref="ErrorSignature.Culprit"/>.</summary>
    public const int MaxCulpritLength = 300;

    // How much of an exception's text is read: frames past these are never among the top ones.
    private const int MaxTextLength = 64 * 1024;
    private const int MaxLines = 1000;
    private const int MaxLineLength = 2000;
    private const int MaxFrameLength = 200;
    private const int MaxNormalizedMessageLength = 500;

    // Bumped when the inputs change, so a new scheme never collides with an old one.
    private const string Version = "v1";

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
            ? string.Join('\n', [Version, "event", type, .. parsed.Frames])
            : string.Join('\n', Version, "event", type, "message:" + NormalizeMessage(parsed.Message));
        return new ErrorSignature(
            Hash(key),
            ErrorSource.Event,
            parsed.Type,
            Title(parsed.Type, parsed.Message, fallback: e.Message),
            parsed.Frames.Count > 0 ? Cut(parsed.Frames[0], MaxCulpritLength) : null);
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

        var name = NormalizeMessage(span.Name);
        var key = string.Join('\n', Version, "span", span.Service ?? "", name, type ?? "");
        var title = type is not null || !string.IsNullOrWhiteSpace(message)
            ? Title(type, message ?? "", fallback: span.StatusMessage)
            : Title(null, span.StatusMessage ?? "", fallback: "Error");
        return new ErrorSignature(Hash(key), ErrorSource.Span, type, title, Cut(span.Name, MaxCulpritLength));
    }

    /// <summary>
    /// <paramref name="events"/> with <see cref="LogEvent.ErrorGroup"/> set from each event's exception (cleared without
    /// one): the same list when no event changes.
    /// </summary>
    public static IReadOnlyList<LogEvent> Assign(IReadOnlyList<LogEvent> events)
    {
        LogEvent[]? changed = null;
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            var group = Of(e)?.Fingerprint;
            if (group != e.ErrorGroup)
            {
                changed ??= [.. events];
                changed[i] = e with { ErrorGroup = group };
            }
        }

        return changed ?? events;
    }

    /// <summary><see cref="Assign(IReadOnlyList{LogEvent})"/> for spans.</summary>
    public static IReadOnlyList<Span> Assign(IReadOnlyList<Span> spans)
    {
        Span[]? changed = null;
        for (var i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            var group = Of(s)?.Fingerprint;
            if (group != s.ErrorGroup)
            {
                changed ??= [.. spans];
                changed[i] = s with { ErrorGroup = group };
            }
        }

        return changed ?? spans;
    }

    /// <summary>
    /// Reads an exception's text: its type and message (from its first line, or a Python traceback's last) and its top
    /// <see cref="TopFrames"/> normalized frames. <paramref name="typeHint"/> and <paramref name="messageHint"/> (OTLP's
    /// <c>exception.type</c> and <c>exception.message</c>) win over what the text says.
    /// </summary>
    public static ParsedError Parse(string text, string? typeHint = null, string? messageHint = null)
    {
        var lines = Lines(text);
        string? type;
        string message;
        List<string> frames;
        if (lines.FindLastIndex(l => l.TrimEnd() == "Traceback (most recent call last):") is var traceback and >= 0)
        {
            (type, message, frames) = ParsePython(lines, traceback);
        }
        else
        {
            var header = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";
            (type, message) = ParseHeader(header);
            frames = ParseFrames(lines);
        }

        return new ParsedError(
            string.IsNullOrWhiteSpace(typeHint) ? type : typeHint.Trim(),
            string.IsNullOrWhiteSpace(messageHint) ? message : messageHint.Trim(),
            frames);
    }

    /// <summary>
    /// A message with what varies between occurrences replaced: GUIDs, quoted text, hex and numbers become <c>&lt;guid&gt;</c>,
    /// <c>&lt;str&gt;</c>, <c>&lt;hex&gt;</c> and <c>&lt;n&gt;</c>; runs of whitespace one space.
    /// </summary>
    public static string NormalizeMessage(string message)
    {
        var text = Cut(message, MaxLineLength * 4);
        text = GuidPattern().Replace(text, "<guid>");
        text = QuotedPattern().Replace(text, "<str>");
        text = HexPattern().Replace(text, "<hex>");
        text = NumberPattern().Replace(text, "<n>");
        text = WhitespacePattern().Replace(text, " ").Trim();
        return Cut(text, MaxNormalizedMessageLength);
    }

    private static string Hash(string key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
        return Convert.ToHexStringLower(hash[..(FingerprintLength / 2)]);
    }

    private static string Title(string? type, string message, string? fallback)
    {
        var first = FirstLine(message);
        if (first.Length == 0 && type is null)
        {
            first = FirstLine(fallback ?? "");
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

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];

    private static string? StringAttribute(IReadOnlyDictionary<string, JsonElement> attributes, string name) =>
        attributes.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;

    private static List<string> Lines(string text)
    {
        var lines = new List<string>();
        foreach (var line in Cut(text, MaxTextLength).AsSpan().EnumerateLines())
        {
            if (lines.Count == MaxLines)
            {
                break;
            }

            lines.Add(line.Length > MaxLineLength ? line[..MaxLineLength].ToString() : line.ToString());
        }

        return lines;
    }

    // `Unhandled exception. System.X: m` (.NET console), `Exception in thread "main" java.lang.X: m`, `Uncaught TypeError: m`.
    private static (string? Type, string Message) ParseHeader(string header)
    {
        header = HeaderPrefixPattern().Replace(header, "");
        var match = HeaderPattern().Match(header);
        return match.Success
            ? (match.Groups["type"].Value, match.Groups["msg"].Value.Trim())
            : (null, header);
    }

    /// <summary>The frames of a stack trace in any of the formats read, closest to the throw first.</summary>
    private static List<string> ParseFrames(List<string> lines)
    {
        var frames = new List<string>(TopFrames);
        for (var i = 0; i < lines.Count && frames.Count < TopFrames; i++)
        {
            var line = lines[i];
            string? frame = null;
            // Java first: its frames are .NET-shaped too, but name a source file (or none) in the parentheses.
            if (JavaFramePattern().Match(line) is { Success: true } java)
            {
                frame = JavaFrame(java.Groups["method"].Value);
            }
            else if (DotNetFramePattern().Match(line) is { Success: true } dotnet)
            {
                frame = DotNetFrame(dotnet.Groups["method"].Value);
            }
            else if (V8FramePattern().Match(line) is { Success: true } v8)
            {
                frame = JsFrame(v8.Groups["fn"].Success ? v8.Groups["fn"].Value : null, v8.Groups["loc"].Success ? v8.Groups["loc"].Value : v8.Groups["bare"].Value);
            }
            else if (GoFileLinePattern().IsMatch(line) && i > 0 && GoFunctionPattern().Match(lines[i - 1]) is { Success: true } go)
            {
                frame = GoFrame(go.Groups["fn"].Value);
            }
            else if (GeckoFramePattern().Match(line) is { Success: true } gecko)
            {
                frame = JsFrame(gecko.Groups["fn"].Value, gecko.Groups["loc"].Value);
            }

            if (frame is { Length: > 0 })
            {
                frames.Add(Cut(frame, MaxFrameLength));
            }
        }

        return frames;
    }

    // The last traceback (the exception that ended the program, after any "During handling..." ones): its frames
    // innermost first, and the `Type: message` line after them.
    private static (string? Type, string Message, List<string> Frames) ParsePython(List<string> lines, int traceback)
    {
        var all = new List<string>();
        var i = traceback + 1;
        for (; i < lines.Count; i++)
        {
            var line = lines[i];
            if (PythonFramePattern().Match(line) is { Success: true } match)
            {
                all.Add(PythonFrame(match.Groups["file"].Value, match.Groups["fn"].Value));
            }
            else if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                break;
            }
        }

        var header = i < lines.Count ? lines[i].Trim() : "";
        var (type, message) = ParseHeader(header);
        all.Reverse();
        return (type, message, all.Take(TopFrames).ToList());
    }

    // .NET: `Ns.Type.<Method>d__4.MoveNext()`, `Ns.Type.<>c__DisplayClass5_0.<Method>b__0(Order o)`, `List`1.ForEach(Action`1)`.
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
        return Clean(WithoutBrackets(name));
    }

    // Java: `java.base/java.util.ArrayList.forEach`, `Foo$$Lambda$14/0x0000000800c03000.accept`, `Foo.lambda$main$0`, `Foo$1.run`.
    private static string? JavaFrame(string method)
    {
        var name = JavaModulePattern().Replace(method, "");
        name = JavaLambdaClassPattern().Replace(name, "$$$$Lambda");
        name = JavaLambdaMethodPattern().Replace(name, "lambda$$$1");
        name = JavaGeneratedPattern().Replace(name, "$$$$$1");
        name = JavaAnonymousPattern().Replace(name, "$$");
        return Clean(name);
    }

    // JavaScript: the function (without `async `, `new `, `[as alias]`), else the file's module (`<anonymous>` there).
    private static string? JsFrame(string? fn, string location)
    {
        if (location.StartsWith("node:internal", StringComparison.Ordinal) || location == "<anonymous>" && fn is null)
        {
            return null;
        }

        var module = JsModule(location);
        if (fn is not null)
        {
            fn = JsAliasPattern().Replace(fn, "");
            fn = JsKeywordPattern().Replace(fn, "").Trim();
        }

        var name = string.IsNullOrEmpty(fn) ? "<anonymous>" : fn;
        return Clean(module is null ? name : $"{module}:{name}");
    }

    // A script's module: its file name without directories, query, line, column, extension or bundler hash.
    private static string? JsModule(string location)
    {
        var path = JsLineColumnPattern().Replace(location.Trim(), "");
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
        file = JsBundleHashPattern().Replace(file, "");
        return file.Length == 0 ? null : file;
    }

    // Go: `main.(*Server).handle`, `main.main.func1`, `pkg.Map[...]`; the runtime's own panic frames are dropped.
    private static string? GoFrame(string fn)
    {
        if (fn.StartsWith("runtime.", StringComparison.Ordinal) || fn.StartsWith("runtime/debug.", StringComparison.Ordinal) || fn == "panic")
        {
            return null;
        }

        var name = GoClosurePattern().Replace(fn, ".func");
        return Clean(WithoutBrackets(name));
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

    // Python: the module (the file's folder and name, without the extension) and the function.
    private static string PythonFrame(string file, string fn)
    {
        var parts = file.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stem = parts.Length == 0 ? file : Path.GetFileNameWithoutExtension(parts[^1]);
        var module = parts.Length >= 2 && stem == "__init__" ? parts[^2]
            : parts.Length >= 2 ? $"{parts[^2]}.{stem}"
            : stem;
        return Clean($"{module}.{fn.Trim()}") ?? fn;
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

    [GeneratedRegex(@"^(?:Unhandled [Ee]xception\.?\s*|Exception in thread ""[^""]*""\s*|Uncaught\s+(?:\(in promise\)\s*)?)")]
    private static partial Regex HeaderPrefixPattern();

    // A type is one word (dots, `+`, `$`, generic arity allowed) before a colon, or the whole line.
    [GeneratedRegex(@"^(?<type>[\p{L}_$][\p{L}\p{N}_$.+`<>\[\],-]*)(?:\s*:\s*(?<msg>.*))?$")]
    private static partial Regex HeaderPattern();

    [GeneratedRegex(@"^\s+at (?<method>[^\s(]+(?:\[[^\]]*\])?\([^)]*\))(?: in .*)?$")]
    private static partial Regex DotNetFramePattern();

    [GeneratedRegex(@"^\s*at (?<method>[\w$./@<>-]+)\((?:[\w$.-]+\.(?:java|kt|scala|groovy|clj)(?::\d+)?|Native Method|Unknown Source(?::\d+)?)\)(?: ~?\[.*\])?$")]
    private static partial Regex JavaFramePattern();

    [GeneratedRegex(@"^\s*at (?:(?<fn>[^()]+?) \((?<loc>[^()]*)\)|(?<bare>[^\s()]+:\d+:\d+))$")]
    private static partial Regex V8FramePattern();

    [GeneratedRegex(@"^(?<fn>[^@\s]*)@(?<loc>\S+:\d+:\d+)$")]
    private static partial Regex GeckoFramePattern();

    [GeneratedRegex(@"^(?<fn>[\p{L}_][\w./*()\[\]{}$~%-]*?)\((?:[^()]*)\)$")]
    private static partial Regex GoFunctionPattern();

    [GeneratedRegex(@"^\t\S.*\.go:\d+(?: \+0x[0-9a-f]+)?$")]
    private static partial Regex GoFileLinePattern();

    [GeneratedRegex(@"^\s*File ""(?<file>[^""]+)"", line \d+, in (?<fn>.+)$")]
    private static partial Regex PythonFramePattern();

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

    [GeneratedRegex(@"\$\d+(?=[.$]|$)")]
    private static partial Regex JavaAnonymousPattern();

    [GeneratedRegex(@"\s*\[as [^\]]*\]")]
    private static partial Regex JsAliasPattern();

    [GeneratedRegex(@"^(?:async\s+|new\s+)+")]
    private static partial Regex JsKeywordPattern();

    [GeneratedRegex(@"(?::\d+)+$")]
    private static partial Regex JsLineColumnPattern();

    [GeneratedRegex(@"\.(?:m?js|cjs|ts|tsx|jsx|mts|cts)$")]
    private static partial Regex JsExtensionPattern();

    [GeneratedRegex(@"[.-](?:[0-9a-fA-F]{6,}|(?=[0-9A-Za-z_]*\d)(?=[0-9A-Za-z_]*[A-Za-z])[0-9A-Za-z_]{8})$")]
    private static partial Regex JsBundleHashPattern();

    [GeneratedRegex(@"\.func\d+(?:\.\d+)*")]
    private static partial Regex GoClosurePattern();

    [GeneratedRegex(@"\s*\+?0x[0-9a-fA-F]+|(?<=[^0-9A-Za-z])[0-9a-f]{12,}(?=[^0-9A-Za-z]|$)")]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"'[^'\r\n]{0,500}'|""[^""\r\n]{0,500}""|`[^`\r\n]{0,500}`|‘[^’\r\n]{0,500}’|“[^”\r\n]{0,500}”")]
    private static partial Regex QuotedPattern();

    [GeneratedRegex(@"\b0[xX][0-9a-fA-F]+\b|\b(?=[0-9a-fA-F]*\d)(?=[0-9a-fA-F]*[a-fA-F])[0-9a-fA-F]{8,}\b")]
    private static partial Regex HexPattern();

    [GeneratedRegex(@"\d+(?:[.,]\d+)*")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();
}
