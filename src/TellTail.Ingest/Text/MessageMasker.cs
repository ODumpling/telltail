using System.Text;

namespace TellTail.Ingest.Text;

/// <summary>
/// Masks what varies between occurrences of a log message, so lines that differ only in their values read the same:
/// <c>User 42 signed in from 10.0.0.7</c> and <c>User 7 signed in from 10.0.0.9</c> both become
/// <c>User &lt;n&gt; signed in from &lt;ip&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// What is masked, and its placeholder: JWTs <c>&lt;jwt&gt;</c>, URLs (scheme and host kept, path, query and fragment
/// <c>/&lt;path&gt;</c>), e-mail addresses <c>&lt;email&gt;</c>, GUIDs <c>&lt;guid&gt;</c>, dates and times
/// (<c>2026-12-07T10:00:00Z</c>, <c>2026/12/07 10:00:00,123</c>, <c>10:00:00</c>, and with a month name:
/// <c>07/Dec/2026:10:00:00 +0000</c>, <c>Dec  7 10:00:00</c>, <c>Mon Dec 07 10:00:00 2026</c>,
/// <c>Mon, 07 Dec 2026 10:00:00 GMT</c>) <c>&lt;ts&gt;</c>, MAC addresses <c>&lt;mac&gt;</c>, IPv4 and IPv6 addresses
/// <c>&lt;ip&gt;</c>, Unix paths of two or more segments and Windows paths <c>&lt;path&gt;</c>, quoted text
/// (<c>'…'</c>, <c>"…"</c>, <c>`…`</c>, curly quotes; up to 500 characters on one line, opening at the start of a word)
/// <c>&lt;str&gt;</c>, except a key (<c>{"level":</c>, whose text is masked like any other and keeps its quotes) and a
/// key's value (below), hex (<c>0x1f</c>, or 7 or more hex digits with a letter and two digits or digits and letters
/// interleaved) <c>&lt;hex&gt;</c>, random-looking ids (12 or more letters and digits
/// alternating at least three times, or 20 or more with a digit) <c>&lt;id&gt;</c>, Kubernetes pod name suffixes
/// (<c>payments-7d9f8c6b5-x2k4p</c> to <c>payments-&lt;pod&gt;</c>), and numbers (<c>42</c>, <c>1.5</c>, <c>1,024</c>,
/// also ending words: <c>v2</c> to <c>v&lt;n&gt;</c>, but not the one run of digits inside a name: <c>k8s</c>)
/// <c>&lt;n&gt;</c>. Runs of whitespace become one space. The placeholders are those error grouping's message
/// normalisation uses, plus <c>&lt;ts&gt;</c>, <c>&lt;ip&gt;</c>, <c>&lt;mac&gt;</c>, <c>&lt;id&gt;</c> and
/// <c>&lt;*&gt;</c>.
/// </para>
/// <para>
/// A key's value, in JSON (<c>"key":"value"</c>) or a <c>key=value</c> pair (quoted or not), follows one rule: under a key
/// that holds a message, an error, a reason or a level (<c>msg</c>, <c>*message</c>, <c>error</c>, <c>level</c>, ...) its
/// text is masked like any other; a value that is only placeholders once masked is those (<c>"10.0.0.1"</c> is
/// <c>"&lt;ip&gt;"</c>); a short plain word (<c>ok</c>, <c>miss</c>, <c>GET</c>) stays, unless its key names one of many
/// things (<c>user</c>, <c>host</c>, <c>*_id</c>, <c>sessionid</c>, <c>user.*</c>, <c>*_ip</c>, <c>*.login</c>,
/// <c>owner</c>, <c>display_name</c>, ..., read word by word: <c>user.name</c>, <c>user_name</c> and <c>userName</c> alike);
/// anything else (several words, a user agent, a name) varies whole: <c>&lt;str&gt;</c> when quoted, <c>&lt;*&gt;</c> when
/// not, and an unquoted person's name with the capitalised words after it (<c>user_name=Alice Smith</c> is
/// <c>user_name=&lt;*&gt;</c>).
/// </para>
/// <para>
/// Deterministic and linear: one pass over the first <see cref="MaxInputLength"/> characters, where each position is
/// read a bounded number of times: every look-ahead stops within a word, within a fixed number of characters or within
/// the value of a pair, or is remembered and not read again (the closing quote of each kind of quote, the end of a URL
/// and of a Windows path), and the text inside a quote, a URL's host or a pair's value is masked once more on its own.
/// No regular expressions. The result is at most <see cref="MaxLength"/> characters, then <c>…</c> when cut (never inside
/// a placeholder or between the halves of a surrogate pair).
/// </para>
/// </remarks>
public static class MessageMasker
{
    /// <summary>Characters of a message read; the rest is cut (and the result ends in <c>…</c>).</summary>
    public const int MaxInputLength = 4096;

    /// <summary>Longest result, before the <c>…</c> that marks a cut.</summary>
    public const int MaxLength = 500;

    /// <summary>Longest quoted text masked as <c>&lt;str&gt;</c>, quotes excluded.</summary>
    public const int MaxQuotedLength = 500;

    /// <summary>Appended to a result that was cut.</summary>
    public const char Cut = '…';

    private const int MaxSchemeLength = 16;
    private const int MaxAuthorityLength = 255;
    private const int MaxEmailLocalLength = 64;
    private const int MaxDomainLabelLength = 63;
    private const int MaxDomainLabels = 9;
    private const int MaxIpv6Length = 45;
    private const int MaxPlainValueLength = 24;

    // A person's name in an unquoted value (user_name=Alice Smith): at most this many words after the first, each at most
    // this long (NameWords).
    private const int MaxNameWords = 2;
    private const int MaxNameWordLength = 24;

    // Longest key a key=value pair's value is told apart by (KeyBefore): longer keys are none of those below.
    private const int MaxKeyLength = 64;

    // Kubernetes generates pod template hashes and pod suffixes from this alphabet (no vowels, no 0, 1 or 3).
    private const string PodAlphabet = "bcdfghjklmnpqrstvwxz2456789";

    // Month and weekday names in dates, three letters each.
    private const string Months = "JanFebMarAprMayJunJulAugSepOctNovDec";
    private const string Weekdays = "MonTueWedThuFriSatSun";

    // Keys whose value says something (a message, an error, a level), so its text is kept (masked like any other); also
    // any key ending in "message" (error_message, exception.message).
    private static readonly string[] MessageKeys =
        ["msg", "message", "error", "err", "reason", "description", "detail", "event", "level", "lvl", "severity"];

    // Keys whose value names one of many things (a user, a host, an id), so even a plain word varies: <str> or <*>. Also
    // (Kind) a key whose last word is one of IdentityWords or whose first word is one of UserWords, that ends in an id
    // (user_id, trace-id, span.id, userId; or one of IdWords and "id": sessionid), or a person's name (PersonNameWords).
    private static readonly string[] IdentityKeys =
        ["user", "username", "userid", "uid", "name", "id", "host", "hostname", "ip", "email", "trace", "traceparent", "span", "session", "request"];

    // Last words of a key that name a user, a host or someone: client_ip, service.host, actor.login, owner, account.
    private static readonly string[] IdentityWords =
        ["login", "email", "ip", "host", "hostname", "owner", "author", "actor", "account", "customer"];

    // First words of a key about the user: user.name, user_email, userAgent, enduser.id.
    private static readonly string[] UserWords = ["user", "enduser"];

    // Words that are an id with "id" after them, in one word: sessionid, requestid, traceid.
    private static readonly string[] IdWords =
        ["session", "request", "trace", "span", "user", "client", "device", "correlation", "transaction", "account", "customer", "tenant"];

    // Words that make "name" after them a person's name (display_name, firstName, owner.name, or one word: fullname). These
    // words are listed rather than the names to keep: "name" after any other word says what something is (service.name,
    // table_name, queue_name, event.name, span.name), and its value is kept when a plain word.
    private static readonly string[] PersonNameWords =
        ["user", "display", "first", "last", "middle", "full", "given", "family", "nick", "real", "owner", "customer", "author", "account"];

    /// <summary>
    /// <paramref name="message"/> with what varies masked (see <see cref="MessageMasker"/>): at most
    /// <see cref="MaxLength"/> characters, plus <see cref="Cut"/> when cut.
    /// </summary>
    public static string Mask(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var input = message.AsSpan();
        var cut = false;
        if (input.Length > MaxInputLength)
        {
            input = input[..(char.IsHighSurrogate(input[MaxInputLength - 1]) ? MaxInputLength - 1 : MaxInputLength)];
            cut = true;
        }

        var output = new StringBuilder(Math.Min(input.Length, MaxLength) + 1);
        cut |= !new Scanner(input, output).Run();
        if (cut)
        {
            output.Append(Cut);
        }

        return output.ToString();
    }

    // Reads the input once, left to right, appending literal text and placeholders to the output.
    private ref struct Scanner(ReadOnlySpan<char> text, StringBuilder output)
    {
        private readonly ReadOnlySpan<char> _text = text;
        private readonly StringBuilder _output = output;

        // Per kind of quote: where the last scan for its closing quote stopped, and whether an opening quote before there
        // can still close (the scan hit its length limit) or can't (it hit a line break, the end, or a closing quote
        // followed by a letter or digit). Each character is then scanned about once per kind of quote, however many open.
        private (int Stop, bool Final)[]? _quotes;

        // The last scans for where a URL and a Windows path end (see Scan): a value's tries at a URL or path that doesn't
        // stop where the value does (k=a://k=a://...) would otherwise read the rest of the text again for each pair.
        private Scanned _urlEnd = Scanned.None;
        private Scanned _windowsPathEnd = Scanned.None;

        // The last quoted key (IsKey): its quotes and the ':' after it; quoted text after the ':' is that key's value.
        private int _keyOpen = -1;
        private int _keyClose = -1;
        private int _keyColon = -1;

        // Whole-input checks that let most messages skip the rarer matchers.
        private readonly bool _hasAt = text.Contains('@');
        private readonly bool _hasScheme = text.IndexOf("://", StringComparison.Ordinal) >= 0;
        private readonly bool _hasJwt = text.IndexOf("eyJ", StringComparison.Ordinal) >= 0;

        // False when the output reached MaxLength (and was cut there).
        public bool Run()
        {
            var i = 0;
            while (i < _text.Length)
            {
                var c = _text[i];
                if (char.IsWhiteSpace(c))
                {
                    var end = i + 1;
                    while (end < _text.Length && char.IsWhiteSpace(_text[end]))
                    {
                        end++;
                    }

                    // One space between words, none at either end.
                    if (_output.Length > 0 && end < _text.Length && !Append(" "))
                    {
                        return false;
                    }

                    i = end;
                    continue;
                }

                if (Token(i, _text.Length) is { Length: > 0 } token)
                {
                    if (!Append(token.Output))
                    {
                        return false;
                    }

                    i += token.Length;
                    continue;
                }

                // A surrogate pair is appended whole.
                var length = char.IsHighSurrogate(c) && i + 1 < _text.Length && char.IsLowSurrogate(_text[i + 1]) ? 2 : 1;
                if (!Append(_text.Slice(i, length)))
                {
                    return false;
                }

                i += length;
            }

            return true;
        }

        private bool Append(ReadOnlySpan<char> value)
        {
            if (_output.Length + value.Length > MaxLength)
            {
                return false;
            }

            _output.Append(value);
            return true;
        }

        // What starts at i (reading no further than end), if anything does: its length and what it becomes.
        private Match Token(int i, int end)
        {
            var c = _text[i];
            var previous = i > 0 ? _text[i - 1] : ' ';
            var start = i == 0 || !char.IsLetterOrDigit(previous);

            if (IsQuote(c) && OpensQuote(previous, i) && Quoted(i, end) is { Length: > 0 } quoted)
            {
                // A key (JSON or a dictionary) names something: its text is masked like any other, rather than the whole
                // of it varying. So is the value after one when it says something (Keyed).
                if (IsKey(i, quoted.Length, end))
                {
                    return Contents(i, quoted.Length);
                }

                return KeyedValueKey(i) ? Keyed(i, quoted.Length, Kind(_text[(_keyOpen + 1).._keyClose])) : quoted;
            }

            if (c == '=' && i > 0 && Value(i, end) is { Length: > 0 } pair)
            {
                return pair;
            }

            if (c == '-' && i > 0 && IsLowerAlphanumeric(previous) && Pod(i, end) is { Length: > 0 } pod)
            {
                return pod;
            }

            if (start && Starting(i, end, previous) is { Length: > 0 } token)
            {
                return token;
            }

            // Numbers inside words too (v2, user42), from the start of a run of digits; but not the one run of digits inside a
            // name (k8s, i18n, log4j), kept as it is.
            if (char.IsAsciiDigit(c) && !char.IsAsciiDigit(previous))
            {
                var number = Number(i, end);
                return char.IsLetter(previous) && InName(i, number, end)
                    ? new Match(number, _text.Slice(i, number).ToString())
                    : new Match(number, "<n>");
            }

            return default;
        }

        // The matchers that only start a word (after a character that isn't a letter or digit).
        private Match Starting(int i, int end, char previous)
        {
            var c = _text[i];
            if (_hasJwt && c == 'e' && !IsTokenCharacter(previous) && Jwt(i, end) is > 0 and var jwt)
            {
                return new Match(jwt, "<jwt>");
            }

            if (char.IsAsciiLetter(c) && NamedDate(i, end) is > 0 and var named)
            {
                return new Match(named, "<ts>");
            }

            if (_hasScheme && char.IsAsciiLetter(c) && Url(i, end) is { Length: > 0 } url)
            {
                return url;
            }

            if (_hasAt && IsEmailLocal(c) && !IsEmailLocal(previous) && Email(i, end) is > 0 and var email)
            {
                return new Match(email, "<email>");
            }

            if (char.IsAsciiHexDigit(c))
            {
                if (Guid(i, end) is > 0 and var guid)
                {
                    return new Match(guid, "<guid>");
                }

                if (Mac(i, end) is > 0 and var mac)
                {
                    return new Match(mac, "<mac>");
                }
            }

            if (char.IsAsciiDigit(c))
            {
                if (Timestamp(i, end) is > 0 and var timestamp)
                {
                    return new Match(timestamp, "<ts>");
                }

                if (Ipv4(i, end) is > 0 and var ipv4)
                {
                    return new Match(ipv4, "<ip>");
                }
            }

            if ((char.IsAsciiHexDigit(c) || c == ':') && Ipv6(i, end) is > 0 and var ipv6)
            {
                return new Match(ipv6, "<ip>");
            }

            if ((c is '/' or '~' or '.' && !IsPathNeighbour(previous)) && UnixPath(i, end) is > 0 and var unixPath)
            {
                return new Match(unixPath, "<path>");
            }

            if ((char.IsAsciiLetter(c) || c == '\\') && WindowsPath(i, end) is > 0 and var windowsPath)
            {
                return new Match(windowsPath, "<path>");
            }

            if (char.IsAsciiHexDigit(c) && Hex(i, end) is > 0 and var hex)
            {
                return new Match(hex, "<hex>");
            }

            if (char.IsAsciiLetterOrDigit(c) && Id(i, end) is > 0 and var id)
            {
                return new Match(id, "<id>");
            }

            return default;
        }

        // A whole value of a key=value pair, if one matcher takes all of [i, end): what it becomes.
        private string? Whole(int i, int end)
        {
            var c = _text[i];
            var match = Starting(i, end, '=');
            if (match.Length == end - i)
            {
                return match.Output;
            }

            return char.IsAsciiDigit(c) && Number(i, end) == end - i ? "<n>" : null;
        }

        // `key=value`: the value masked as its key says (Keyed); `=` itself is kept.
        private Match Value(int i, int end)
        {
            var key = _text[i - 1];
            if (!(char.IsLetterOrDigit(key) || key is '_' or '.' or '-') || i + 1 >= end)
            {
                return default;
            }

            var first = _text[i + 1];
            if (char.IsWhiteSpace(first) || first == '=')
            {
                return default;
            }

            var kind = Kind(KeyBefore(i));
            if (IsQuote(first))
            {
                return Quoted(i + 1, end) is { Length: > 0 } quoted
                    ? new Match(quoted.Length + 1, "=" + Keyed(i + 1, quoted.Length, kind).Output)
                    : default;
            }

            // A whole token (a URL with its own query string, a number list), up to where a value ends.
            var token = Starting(i + 1, end, '=');
            if (token.Length == 0 && char.IsAsciiDigit(first))
            {
                token = new Match(Number(i + 1, end), "<n>");
            }

            var after = i + 1 + token.Length;
            if (token.Length > 0 && (after == end || char.IsWhiteSpace(_text[after]) || (IsValueEnd(_text[after]) && _text[after] != '=')))
            {
                return Unquoted(i, after, end, kind, token.Output);
            }

            var stop = ValueEnd(i + 1, end);
            if (stop == i + 1)
            {
                return default;
            }

            var masked = Whole(i + 1, stop);
            if (masked is null)
            {
                var text = new StringBuilder(stop - i - 1);
                new Scanner(_text[(i + 1)..stop], text).Run();
                masked = text.ToString();
            }

            return Unquoted(i, stop, end, kind, masked);
        }

        // Where an unquoted value starting at i ends: at whitespace or a character that ends a value (IsValueEnd), but a
        // closing bracket whose opening one is in the value is in it too (route=/users/{id}, f=g(x)). Reads up to there.
        private readonly int ValueEnd(int i, int end)
        {
            int parens = 0, squares = 0, braces = 0, angles = 0;
            for (; i < end && !char.IsWhiteSpace(_text[i]); i++)
            {
                switch (_text[i])
                {
                    case '(':
                        parens++;
                        break;
                    case '[':
                        squares++;
                        break;
                    case '{':
                        braces++;
                        break;
                    case '<':
                        angles++;
                        break;
                    case ')' when parens > 0:
                        parens--;
                        continue;
                    case ']' when squares > 0:
                        squares--;
                        continue;
                    case '}' when braces > 0:
                        braces--;
                        continue;
                    case '>' when angles > 0:
                        angles--;
                        continue;
                }

                if (IsValueEnd(_text[i]))
                {
                    break;
                }
            }

            return i;
        }

        // The unquoted value [i + 1, stop) of the pair whose '=' is at i, masked to masked, as its key says (Keyed): its text
        // masked, or <*> when it varies whole; for a person's name that varies whole, with the capitalised words after it
        // (NameWords): user_name=Alice Smith is user_name=<*>.
        private readonly Match Unquoted(int i, int stop, int end, KeyKind kind, string masked)
        {
            var value = kind == KeyKind.Message || IsMasked(masked) || (kind == KeyKind.Other && IsPlainWord(_text[(i + 1)..stop]))
                ? masked
                : "<*>";
            if (kind == KeyKind.PersonName && value == "<*>")
            {
                stop = NameWords(stop, end);
            }

            return new Match(stop - i, "=" + value);
        }

        // Where the capitalised words of a person's name that go on at i end (the Smith of user_name=Alice Smith): at most
        // MaxNameWords of them, each after a space or tab, an upper-case letter then letters, ' or - (O'Brien, McKay), not
        // followed by a digit, '=' (the next pair's key), '_', '@', '/' or '\'. Reads a bounded number of characters.
        private readonly int NameWords(int i, int end)
        {
            for (var words = 0; words < MaxNameWords; words++)
            {
                if (i + 1 >= end || _text[i] is not (' ' or '\t') || !char.IsUpper(_text[i + 1]))
                {
                    return i;
                }

                var j = i + 2;
                while (j < end && j - i <= MaxNameWordLength && (char.IsLetter(_text[j]) || _text[j] is '\'' or '-'))
                {
                    j++;
                }

                if (j < end && (char.IsLetterOrDigit(_text[j]) || _text[j] is '=' or '_' or '@' or '/' or '\\'))
                {
                    return i;
                }

                i = j;
            }

            return i;
        }

        // The key of a key=value pair whose '=' is at i: the characters before it that can be in one (at most MaxKeyLength
        // of them; a longer key is none of the listed ones, so empty).
        private readonly ReadOnlySpan<char> KeyBefore(int i)
        {
            var from = i;
            while (from > 0 && i - from <= MaxKeyLength && IsTokenCharacter(_text[from - 1]))
            {
                from--;
            }

            return i - from > MaxKeyLength ? [] : _text[from..i];
        }

        // Quoted text from the quote at i to its closing quote, on one line, followed by the end or not a letter or digit.
        private Match Quoted(int i, int end)
        {
            var open = _text[i];
            var close = ClosingQuote(open);
            var kind = QuoteKind(open);
            var limit = Math.Min(end, i + 1 + MaxQuotedLength + 1);
            var j = i + 1;
            _quotes ??= new (int, bool)[5];
            if (i < _quotes[kind].Stop)
            {
                if (_quotes[kind].Final)
                {
                    return default;
                }

                // Nothing before where the last scan stopped closes it.
                j = _quotes[kind].Stop;
            }

            for (; j < limit; j++)
            {
                var c = _text[j];
                if (c is '\n' or '\r')
                {
                    _quotes[kind] = (j, true);
                    return default;
                }

                if (c == '\\' && close is '"' or '\'' or '`')
                {
                    // An escaped character (\" inside "...") doesn't close it.
                    j++;
                    continue;
                }

                if (c == close)
                {
                    if (j + 1 < end && char.IsLetterOrDigit(_text[j + 1]))
                    {
                        _quotes[kind] = (j, true);
                        return default;
                    }

                    return new Match(j + 1 - i, "<str>");
                }
            }

            _quotes[kind] = (j, j >= end);
            return default;
        }

        // The quoted text of the given length at i with its contents masked like any text, its quotes kept; <str> when that
        // would be too long.
        private Match Contents(int i, int length)
        {
            var masked = new StringBuilder(length);
            return new Scanner(_text[(i + 1)..(i + length - 1)], masked).Run() && masked.Length + 2 <= MaxLength
                ? new Match(length, _text[i] + masked.ToString() + _text[i + length - 1])
                : new Match(length, "<str>");
        }

        // Quoted text at i of the given length that is a key: after { or , (a JSON object's or a dictionary's) and
        // followed by ':', maybe after whitespace. Remembers it and the ':' (KeyedValueKey). Each run of whitespace after a
        // closing quote is read once (only asked for quoted text that matched).
        private bool IsKey(int i, int length, int end)
        {
            var colon = i + length;
            while (colon < end && char.IsWhiteSpace(_text[colon]))
            {
                colon++;
            }

            if (colon < end && _text[colon] == ':' && Before(i) is '{' or ',')
            {
                (_keyOpen, _keyClose, _keyColon) = (i, i + length - 1, colon);
                return true;
            }

            return false;
        }

        // Whether quoted text at i is a key's value: after the ':' (and maybe whitespace) that follows a key IsKey took, so
        // x "name":"ada" is two quoted texts like 'a': b. Each run of whitespace is read once (only asked for quoted text
        // that matched).
        private readonly bool KeyedValueKey(int i)
        {
            var k = i - 1;
            while (k >= 0 && char.IsWhiteSpace(_text[k]))
            {
                k--;
            }

            return k >= 0 && k == _keyColon;
        }

        // The quoted value at i of the given length of a key of the given kind. Its text masked like any other, its quotes
        // kept, when it says something: under a key that holds a message, an error or a level (MessageKeys), when masked it
        // is only placeholders ('10.0.0.1' is '<ip>'), or when it is a short plain word (ok, failed, GET) under a key that
        // doesn't name one of many things (IdentityKeys). Anything else (a name, a user agent, several words, an id) varies
        // whole: <str>. Unquoted values (key=value) follow the same rule (Unquoted).
        private Match Keyed(int i, int length, KeyKind kind)
        {
            var contents = Contents(i, length);
            if (kind == KeyKind.Message)
            {
                return contents;
            }

            var inner = _text[(i + 1)..(i + length - 1)];
            return inner.Length > 0 && contents.Output != "<str>"
                && (IsMasked(contents.Output.AsSpan(1, contents.Output.Length - 2)) || (kind == KeyKind.Other && IsPlainWord(inner)))
                ? contents
                : new Match(length, "<str>");
        }

        // The last character before i that isn't whitespace, or ' ' at the start. Only asked for quoted text that matched,
        // so each run of whitespace is read once.
        private char Before(int i)
        {
            var k = i - 1;
            while (k >= 0 && char.IsWhiteSpace(_text[k]))
            {
                k--;
            }

            return k >= 0 ? _text[k] : ' ';
        }

        // Where a URL (url) or a Windows path that goes on at from ends, reading no further than end, trailing punctuation
        // left out but not before floor. The scan to the first character that ends it is kept (the last per kind) and
        // reused when asked again from inside it: the matchers ask from left to right, so each character is scanned about
        // once per kind however many tries (a URL in each value of k=a://k=a://...) reach it.
        private int Scan(ref Scanned last, int from, int end, int floor, bool url)
        {
            if (from < last.From || from > last.At)
            {
                var at = from;
                while (at < _text.Length && !(url ? IsUrlEnd(_text[at]) : IsWindowsPathEnd(_text[at])))
                {
                    at++;
                }

                var trim = at;
                while (trim > from && IsTrailing(_text[trim - 1], url))
                {
                    trim--;
                }

                last = new Scanned(from, at, trim);
            }

            if (last.At > end)
            {
                // Only when a value is matched whole (Whole): the value's own characters.
                var stop = end;
                while (stop > floor && IsTrailing(_text[stop - 1], url))
                {
                    stop--;
                }

                return stop;
            }

            return last.At <= floor ? last.At : Math.Max(last.Trim, floor);
        }

        // eyJ<base64url>.<base64url>.<base64url, maybe empty>
        private int Jwt(int i, int end)
        {
            if (!_text[i..end].StartsWith("eyJ", StringComparison.Ordinal))
            {
                return 0;
            }

            var j = i;
            for (var part = 0; part < 3; part++)
            {
                var from = j;
                while (j < end && IsBase64Url(_text[j]))
                {
                    j++;
                }

                if (part < 2 && (j == from || j >= end || _text[j] != '.'))
                {
                    return 0;
                }

                if (part < 2)
                {
                    j++;
                }
            }

            return j - i;
        }

        // scheme://authority[/path?query#fragment]: the scheme and the (masked) authority stay, anything after is /<path>.
        private Match Url(int i, int end)
        {
            var j = i + 1;
            while (j < end && j - i <= MaxSchemeLength && (char.IsAsciiLetterOrDigit(_text[j]) || _text[j] is '+' or '.' or '-'))
            {
                j++;
            }

            if (j - i > MaxSchemeLength || !_text[j..end].StartsWith("://", StringComparison.Ordinal))
            {
                return default;
            }

            var scheme = _text[i..j];
            var authorityStart = j + 3;

            // Trailing punctuation ends a sentence rather than the URL.
            var stop = Scan(ref _urlEnd, authorityStart, end, authorityStart, url: true);

            if (stop == authorityStart)
            {
                return default;
            }

            var k = authorityStart;
            while (k < stop && _text[k] is not ('/' or '?' or '#'))
            {
                k++;
            }

            var authority = _text[authorityStart..Math.Min(k, authorityStart + MaxAuthorityLength)];
            var path = k < stop;
            var masked = new StringBuilder(scheme.Length + 3 + authority.Length + 7).Append(scheme).Append("://");
            var at = authority.LastIndexOf('@');
            if (at >= 0)
            {
                masked.Append("<*>@");
                authority = authority[(at + 1)..];
            }

            // The host and port, masked as any text is (an IP address, numbers).
            var host = new StringBuilder(authority.Length);
            new Scanner(authority, host).Run();
            masked.Append(host);
            if (path)
            {
                masked.Append("/<path>");
            }

            return new Match(stop - i, masked.ToString());
        }

        // local@domain.tld: a local part of up to 64 characters, then two to nine domain labels.
        private int Email(int i, int end)
        {
            var j = i;
            while (j < end && j - i <= MaxEmailLocalLength && IsEmailLocal(_text[j]))
            {
                j++;
            }

            if (j == i || j - i > MaxEmailLocalLength || j >= end || _text[j] != '@')
            {
                return 0;
            }

            j++;
            var labels = 0;
            var stop = 0;
            while (labels < MaxDomainLabels)
            {
                var from = j;
                while (j < end && j - from < MaxDomainLabelLength && (char.IsLetterOrDigit(_text[j]) || _text[j] is '-' or '_'))
                {
                    j++;
                }

                if (j == from)
                {
                    break;
                }

                labels++;
                stop = j;
                if (j + 1 < end && _text[j] == '.' && char.IsLetterOrDigit(_text[j + 1]))
                {
                    j++;
                    continue;
                }

                break;
            }

            return labels >= 2 ? stop - i : 0;
        }

        // 8-4-4-4-12 hex digits.
        private int Guid(int i, int end)
        {
            const int length = 36;
            if (end - i < length || (i + length < end && char.IsLetterOrDigit(_text[i + length])))
            {
                return 0;
            }

            for (var k = 0; k < length; k++)
            {
                var c = _text[i + k];
                if (k is 8 or 13 or 18 or 23 ? c != '-' : !char.IsAsciiHexDigit(c))
                {
                    return 0;
                }
            }

            return length;
        }

        // Six pairs of hex digits, all separated by ':' or all by '-'.
        private int Mac(int i, int end)
        {
            const int length = 17;
            if (end - i < length || (i + length < end && (char.IsLetterOrDigit(_text[i + length]) || _text[i + length] is ':' or '-')))
            {
                return 0;
            }

            var separator = _text[i + 2];
            if (separator is not (':' or '-'))
            {
                return 0;
            }

            for (var k = 0; k < length; k++)
            {
                var c = _text[i + k];
                if (k % 3 == 2 ? c != separator : !char.IsAsciiHexDigit(c))
                {
                    return 0;
                }
            }

            return length;
        }

        // A date (yyyy-MM-dd or yyyy/MM/dd) with an optional time, a date with a month name (DayMonthYear), or a time
        // (h:mm:ss), with optional fraction and zone.
        private int Timestamp(int i, int end)
        {
            var j = i;
            if (Digits(j, end, 4) && j + 4 < end && _text[j + 4] is '-' or '/')
            {
                var separator = _text[j + 4];
                if (!(Digits(j + 5, end, 2) && j + 7 < end && _text[j + 7] == separator && Digits(j + 8, end, 2)))
                {
                    return 0;
                }

                j += 10;
                if (j + 1 < end && _text[j] is 'T' or 't' or ' ' or '_' && Time(j + 1, end, afterDate: true) is > 0 and var time)
                {
                    j += 1 + time;
                }
            }
            else if (DayMonthYear(j, end) is > 0 and var date)
            {
                j += date;
            }
            else if (Time(j, end, afterDate: false) is > 0 and var time)
            {
                j += time;
            }
            else
            {
                return 0;
            }

            return j < end && char.IsLetterOrDigit(_text[j]) ? 0 : j - i;
        }

        // A day, a month name and a year: dd/Mon/yyyy:hh:mm:ss[ ±hhmm] (web server access logs: 07/Dec/2026:10:00:00 +0000)
        // or dd Mon yyyy[ hh:mm[:ss]][ zone] (e-mail and HTTP dates: 07 Dec 2026 10:00:00 GMT).
        private int DayMonthYear(int i, int end)
        {
            var day = Digits(i, end, 2) ? 2 : i < end && char.IsAsciiDigit(_text[i]) ? 1 : 0;
            var j = i + day;
            if (day == 0 || j >= end || _text[j] is not ('/' or ' ') || !IsName(j + 1, end, Months))
            {
                return 0;
            }

            var separator = _text[j];
            j += 4;
            if (!(j < end && _text[j] == separator && Digits(j + 1, end, 4)))
            {
                return 0;
            }

            j += 5;
            if (separator == '/')
            {
                if (!(j < end && _text[j] == ':' && Time(j + 1, end, afterDate: false) is > 0 and var time))
                {
                    return 0;
                }

                return j + 1 + time + Zone(j + 1 + time, end) - i;
            }

            if (j + 1 < end && _text[j] == ' ' && Time(j + 1, end, afterDate: true) is > 0 and var clock)
            {
                j += 1 + clock;
            }

            return j + Zone(j, end) - i;
        }

        // A date led by its month name, maybe after a weekday, with its time: Mon dd hh:mm:ss[ yyyy] (syslog's
        // Dec  7 10:00:00, ctime's Mon Dec  7 10:00:00 2026), or a weekday, then DayMonthYear (Mon, 07 Dec 2026 10:00:00 GMT).
        private int NamedDate(int i, int end)
        {
            var j = i;
            if (IsName(j, end, Weekdays))
            {
                j += 3;
                if (j < end && _text[j] == ',')
                {
                    j++;
                }

                j += Spaces(j, end);
                if (j == i + 3 || j >= end)
                {
                    return 0;
                }

                if (char.IsAsciiDigit(_text[j]))
                {
                    return DayMonthYear(j, end) is > 0 and var date && !(j + date < end && char.IsLetterOrDigit(_text[j + date])) ? j + date - i : 0;
                }
            }

            if (!IsName(j, end, Months))
            {
                return 0;
            }

            j += 3;
            var spaces = Spaces(j, end);
            j += spaces;
            var day = Digits(j, end, 2) ? 2 : j < end && char.IsAsciiDigit(_text[j]) ? 1 : 0;
            j += day;
            var time = spaces > 0 && day > 0 && Spaces(j, end) == 1 ? Time(j + 1, end, afterDate: false) : 0;
            if (time == 0)
            {
                return 0;
            }

            j += 1 + time;
            if (Spaces(j, end) == 1 && Digits(j + 1, end, 4) && !(j + 5 < end && char.IsLetterOrDigit(_text[j + 5])))
            {
                j += 5;
            }

            return j < end && char.IsLetterOrDigit(_text[j]) ? 0 : j - i;
        }

        // One or two spaces at i (syslog pads a day to two characters with one), or 0.
        private int Spaces(int i, int end) =>
            i < end && _text[i] == ' ' ? i + 1 < end && _text[i + 1] == ' ' ? 2 : 1 : 0;

        // A three-letter name of names (Months or Weekdays) at i, in any case, not followed by a letter.
        private bool IsName(int i, int end, string names)
        {
            if (i + 3 > end || (i + 3 < end && char.IsLetter(_text[i + 3])))
            {
                return false;
            }

            for (var k = 0; k < names.Length; k += 3)
            {
                if (_text.Slice(i, 3).Equals(names.AsSpan(k, 3), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        // A zone after a space: ±hhmm, GMT or UTC; or 0.
        private int Zone(int i, int end)
        {
            if (!(i + 1 < end && _text[i] == ' '))
            {
                return 0;
            }

            var length = _text[i + 1] is '+' or '-' && Digits(i + 2, end, 4) ? 5
                : _text[(i + 1)..end].StartsWith("GMT", StringComparison.Ordinal) || _text[(i + 1)..end].StartsWith("UTC", StringComparison.Ordinal) ? 3
                : 0;
            return length > 0 && !(i + 1 + length < end && char.IsLetterOrDigit(_text[i + 1 + length])) ? 1 + length : 0;
        }

        // h:mm:ss or hh:mm:ss (a date's time may skip the seconds), a fraction (. or ,) and a zone (Z, ±hh[:]mm, ±hh).
        private int Time(int i, int end, bool afterDate)
        {
            var hours = Digits(i, end, 2) ? 2 : i < end && char.IsAsciiDigit(_text[i]) ? 1 : 0;
            var j = i + hours;
            if (hours == 0 || !(j + 2 < end && _text[j] == ':' && Digits(j + 1, end, 2)))
            {
                return 0;
            }

            j += 3;
            var seconds = j + 2 < end && _text[j] == ':' && Digits(j + 1, end, 2);
            if (!seconds && (hours == 1 || !afterDate))
            {
                // A time on its own needs its seconds (12:30 could be anything).
                return 0;
            }

            if (seconds)
            {
                j += 3;
                if (j + 1 < end && _text[j] is '.' or ',' && char.IsAsciiDigit(_text[j + 1]))
                {
                    j++;
                    while (j < end && char.IsAsciiDigit(_text[j]))
                    {
                        j++;
                    }
                }
            }

            if (j < end && _text[j] is 'Z' or 'z')
            {
                j++;
            }
            else if (j + 2 < end && _text[j] is '+' or '-' && Digits(j + 1, end, 2))
            {
                j += 3;
                if (j + 2 < end && _text[j] == ':' && Digits(j + 1, end, 2))
                {
                    j += 3;
                }
                else if (Digits(j, end, 2))
                {
                    j += 2;
                }
            }

            return j - i;
        }

        // a.b.c.d (each 0-255), an optional /prefix; not part of a longer dotted number.
        private int Ipv4(int i, int end)
        {
            var j = i;
            for (var part = 0; part < 4; part++)
            {
                if (part > 0)
                {
                    if (j >= end || _text[j] != '.')
                    {
                        return 0;
                    }

                    j++;
                }

                var from = j;
                var value = 0;
                while (j < end && j - from < 3 && char.IsAsciiDigit(_text[j]))
                {
                    value = (value * 10) + (_text[j] - '0');
                    j++;
                }

                if (j == from || value > 255 || (j < end && char.IsAsciiDigit(_text[j])))
                {
                    return 0;
                }
            }

            if (j + 1 < end && _text[j] == '.' && char.IsAsciiDigit(_text[j + 1]))
            {
                return 0;
            }

            if (j + 1 < end && _text[j] == '/' && char.IsAsciiDigit(_text[j + 1]))
            {
                var prefix = j + 1;
                while (prefix < end && prefix - j <= 2 && char.IsAsciiDigit(_text[prefix]))
                {
                    prefix++;
                }

                j = prefix;
            }

            return j < end && char.IsLetterOrDigit(_text[j]) ? 0 : j - i;
        }

        // Groups of up to four hex digits separated by ':', with one '::' or eight groups; maybe an IPv4 tail.
        private int Ipv6(int i, int end)
        {
            var j = i;
            var colons = 0;
            var doubleColon = false;
            var digits = 0;
            var group = 0;
            while (j < end && j - i < MaxIpv6Length)
            {
                var c = _text[j];
                if (char.IsAsciiHexDigit(c))
                {
                    if (++group > 4)
                    {
                        return 0;
                    }

                    digits++;
                }
                else if (c == ':')
                {
                    if (j + 1 < end && _text[j + 1] == ':')
                    {
                        if (doubleColon)
                        {
                            return 0;
                        }

                        doubleColon = true;
                        colons++;
                        j++;
                    }

                    colons++;
                    group = 0;
                }
                else if (c == '.' && colons >= 2 && Ipv4(j - group, end) is > 0 and var tail)
                {
                    // ::ffff:10.0.0.1
                    j = j - group + tail;
                    group = 0;
                    break;
                }
                else
                {
                    break;
                }

                j++;
            }

            // A trailing single ':' belongs to the text (a label).
            if (j > i && _text[j - 1] == ':' && !(j - 2 >= i && _text[j - 2] == ':'))
            {
                j--;
                colons--;
            }

            var valid = digits > 0 && (doubleColon ? colons >= 2 : colons == 7);
            return valid && !(j < end && (char.IsLetterOrDigit(_text[j]) || _text[j] is ':' or '.')) ? j - i : 0;
        }

        // [~ | . | ..]/segment/segment[/...][/]: two or more segments.
        private int UnixPath(int i, int end)
        {
            var j = i;
            if (_text[j] == '~')
            {
                j++;
            }
            else if (_text[j] == '.')
            {
                j++;
                if (j < end && _text[j] == '.')
                {
                    j++;
                }
            }

            var segments = 0;
            while (j + 1 < end && _text[j] == '/' && IsPathSegment(_text[j + 1]))
            {
                j++;
                while (j < end && IsPathSegment(_text[j]))
                {
                    j++;
                }

                segments++;
            }

            if (segments < 2)
            {
                return 0;
            }

            return j < end && _text[j] == '/' ? j + 1 - i : j - i;
        }

        // C:\dir\file or \\server\share\...: up to whitespace or a quote.
        private int WindowsPath(int i, int end)
        {
            int j;
            if (char.IsAsciiLetter(_text[i]))
            {
                if (!(i + 2 < end && _text[i + 1] == ':' && _text[i + 2] == '\\'))
                {
                    return 0;
                }

                j = i + 3;
            }
            else if (i + 2 < end && _text[i + 1] == '\\' && char.IsLetterOrDigit(_text[i + 2]))
            {
                j = i + 2;
            }
            else
            {
                return 0;
            }

            return Scan(ref _windowsPathEnd, j, end, i + 3, url: false) - i;
        }

        // Digits at i (length of them, after a letter) that are part of a name: only digits, followed by a letter, and the
        // only digits of the word (k8s, but not a1b2c3, nor the trailing digits of user42). Reads back and on to the word's
        // end or another digit, so the word's characters are read about twice however many runs it has.
        private bool InName(int i, int length, int end)
        {
            var after = i + length;
            if (!Digits(i, end, length) || after >= end || !char.IsLetter(_text[after]))
            {
                return false;
            }

            var k = i - 1;
            while (k >= 0 && char.IsLetter(_text[k]))
            {
                k--;
            }

            if (k >= 0 && char.IsDigit(_text[k]))
            {
                return false;
            }

            while (after < end && char.IsLetter(_text[after]))
            {
                after++;
            }

            return !(after < end && char.IsDigit(_text[after]));
        }

        // 0x1f, or 7+ hex digits with a letter and either two digits or a digit between letters or a letter between
        // digits (a short commit id, not a word with one digit after it: facade1 is facade<n>, like accepted1); a whole word.
        private int Hex(int i, int end)
        {
            var j = i;
            if (i + 2 < end && _text[i] == '0' && _text[i + 1] is 'x' or 'X' && char.IsAsciiHexDigit(_text[i + 2]))
            {
                j = i + 2;
                while (j < end && char.IsAsciiHexDigit(_text[j]))
                {
                    j++;
                }

                return j < end && char.IsLetterOrDigit(_text[j]) ? 0 : j - i;
            }

            int digits = 0, changes = 0;
            while (j < end && char.IsAsciiHexDigit(_text[j]))
            {
                var isDigit = char.IsAsciiDigit(_text[j]);
                digits += isDigit ? 1 : 0;
                changes += j > i && isDigit != char.IsAsciiDigit(_text[j - 1]) ? 1 : 0;
                j++;
            }

            var mixed = digits < j - i && (digits >= 2 || changes >= 2);
            return j - i >= 7 && mixed && !(j < end && char.IsLetterOrDigit(_text[j])) ? j - i : 0;
        }

        // A random-looking run of letters and digits: 12+ alternating at least three times, or 20+ with a digit.
        private int Id(int i, int end)
        {
            var j = i;
            var changes = 0;
            var digits = 0;
            while (j < end && char.IsAsciiLetterOrDigit(_text[j]))
            {
                var digit = char.IsAsciiDigit(_text[j]);
                digits += digit ? 1 : 0;
                if (j > i && digit != char.IsAsciiDigit(_text[j - 1]))
                {
                    changes++;
                }

                j++;
            }

            var length = j - i;
            var random = (length >= 12 && changes >= 3) || (length >= 20 && digits > 0 && digits < length);
            return random && !(j < end && char.IsLetterOrDigit(_text[j])) ? length : 0;
        }

        // -<hash>-<suffix> of a Deployment's pod (6-10 and 5 characters of PodAlphabet, a digit among them).
        private Match Pod(int i, int end)
        {
            var j = i + 1;
            var digit = false;
            while (j < end && j - i <= 11 && PodAlphabet.Contains(_text[j]))
            {
                digit |= char.IsAsciiDigit(_text[j]);
                j++;
            }

            var hash = j - i - 1;
            if (hash is < 6 or > 10 || j >= end || _text[j] != '-')
            {
                return default;
            }

            var suffix = j + 1;
            j = suffix;
            while (j < end && j - suffix < 6 && PodAlphabet.Contains(_text[j]))
            {
                digit |= char.IsAsciiDigit(_text[j]);
                j++;
            }

            if (j - suffix != 5 || !digit || (j < end && (char.IsAsciiLetterOrDigit(_text[j]) || _text[j] is '_' or '-')))
            {
                return default;
            }

            return new Match(j - i, "-<pod>");
        }

        // 42, 1.5, 1,024, 1.2.3: digits, then any number of [.,]digits.
        private int Number(int i, int end)
        {
            var j = i;
            while (j < end && char.IsAsciiDigit(_text[j]))
            {
                j++;
            }

            while (j + 1 < end && _text[j] is '.' or ',' && char.IsAsciiDigit(_text[j + 1]))
            {
                j += 2;
                while (j < end && char.IsAsciiDigit(_text[j]))
                {
                    j++;
                }
            }

            return j - i;
        }

        private bool Digits(int i, int end, int count)
        {
            if (i < 0 || i + count > end)
            {
                return false;
            }

            for (var k = i; k < i + count; k++)
            {
                if (!char.IsAsciiDigit(_text[k]))
                {
                    return false;
                }
            }

            return true;
        }

        // Quoted text opens at the start of the message, after whitespace, or after one of = : ( [ { , <.
        private bool OpensQuote(char previous, int i) =>
            i == 0 || char.IsWhiteSpace(previous) || previous is '=' or ':' or '(' or '[' or '{' or ',' or '<';
    }

    private readonly record struct Match(int Length, string Output);

    // A forward scan (Scanner.Scan): no character in [From, At) ends what was scanned for, and At does (or is the text's
    // end); [Trim, At) is the trailing punctuation just before At, Trim not before From.
    private readonly record struct Scanned(int From, int At, int Trim)
    {
        public static Scanned None => new(0, -1, 0);
    }

    private static bool IsQuote(char c) => c is '\'' or '"' or '`' or '‘' or '“';

    private static int QuoteKind(char open) => open switch
    {
        '\'' => 0,
        '"' => 1,
        '`' => 2,
        '‘' => 3,
        _ => 4,
    };

    private static char ClosingQuote(char open) => open switch
    {
        '‘' => '’',
        '“' => '”',
        _ => open,
    };

    private static bool IsLowerAlphanumeric(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);

    // What a key's value is to its key (Keyed): a message, an identity (a person's name is one, whose unquoted value can
    // be several words: NameWords), or anything else.
    private enum KeyKind
    {
        Other,
        Message,
        Identity,
        PersonName,
    }

    // The kind of a key (any case). A key is read as words, split at any character not a letter or digit ('.', '_', '-')
    // and where upper case starts (userName, requestID, HTTPHost): user.name, user_name and userName are the same key.
    // Only the key itself is read, not the object it is in: {"user":{"login":"ada"}} is told apart by "login", and
    // {"user":{"plan":"pro"}} keeps "pro".
    private static KeyKind Kind(ReadOnlySpan<char> key)
    {
        foreach (var name in MessageKeys)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return KeyKind.Message;
            }
        }

        if (key.EndsWith("message", StringComparison.OrdinalIgnoreCase))
        {
            return KeyKind.Message;
        }

        // The first, next to last and last words.
        Range first = default, previous = default, last = default;
        var words = 0;
        for (var at = 0; at < key.Length;)
        {
            if (!char.IsLetterOrDigit(key[at]))
            {
                at++;
                continue;
            }

            var from = at++;
            while (at < key.Length && char.IsLetterOrDigit(key[at]) && !StartsWord(key, at))
            {
                at++;
            }

            (previous, last) = (last, from..at);
            if (words++ == 0)
            {
                first = last;
            }
        }

        if (words == 0)
        {
            return KeyKind.Other;
        }

        var lastWord = key[last];

        // A person's name: user_name, display_name, firstName, user.name, owner_name, or one word: displayname, fullname.
        // "name" after any other word says what something is and stays (service.name, table_name, event.name, job_name).
        if ((words > 1 && lastWord.Equals("name", StringComparison.OrdinalIgnoreCase) && IsAny(key[previous], PersonNameWords))
            || (lastWord.Length > 4 && lastWord.EndsWith("name", StringComparison.OrdinalIgnoreCase) && IsAny(lastWord[..^4], PersonNameWords)))
        {
            return KeyKind.PersonName;
        }

        // An id: the last of several words (user_id, trace-id, span.id, requestId, requestID), or one word that is an id's
        // kind and "id" (sessionid, requestid, traceid).
        var id = lastWord.Equals("id", StringComparison.OrdinalIgnoreCase)
            ? words > 1
            : lastWord.Length > 2 && lastWord.EndsWith("id", StringComparison.OrdinalIgnoreCase) && IsAny(lastWord[..^2], IdWords);

        // Or a key about the user (user.email, user_agent, enduser.id), one whose last word names a host, a login or someone
        // (client_ip, service.host, actor.login, owner, account), or one of the listed keys (name, trace, session).
        return id || IsAny(key[first], UserWords) || IsAny(lastWord, IdentityWords) || IsAny(key, IdentityKeys)
            ? KeyKind.Identity
            : KeyKind.Other;
    }

    // Whether a word of a key starts at i (Kind): an upper-case letter after a lower-case one (userName), or before a
    // lower-case one after another upper-case letter (HTTPHost, requestID).
    private static bool StartsWord(ReadOnlySpan<char> key, int i) =>
        char.IsUpper(key[i]) && (char.IsLower(key[i - 1]) || (char.IsUpper(key[i - 1]) && i + 1 < key.Length && char.IsLower(key[i + 1])));

    private static bool IsAny(ReadOnlySpan<char> word, string[] words)
    {
        foreach (var name in words)
        {
            if (word.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTokenCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-';

    private static bool IsBase64Url(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    private static bool IsEmailLocal(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '%' or '+' or '-';

    private static bool IsPathSegment(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '@' or '~' or '+' or '-';

    // A path doesn't start after these (it would be part of a longer token: a URL, a/b/c ratios, a relative name).
    private static bool IsPathNeighbour(char c) => char.IsLetterOrDigit(c) || c is '_' or '/' or ':' or '.' or '<' or '>' or '~' or '-';

    private static bool IsUrlEnd(char c) => char.IsWhiteSpace(c) || IsQuote(c) || c is '<' or '>' or '’' or '”';

    private static bool IsWindowsPathEnd(char c) => char.IsWhiteSpace(c) || IsQuote(c) || c is '<' or '>' or '|';

    // Punctuation that ends a sentence rather than a URL or path (a URL's ! and ? too).
    private static bool IsTrailing(char c, bool url) => c is '.' or ',' or ';' or ':' or ')' or ']' || (url && c is '!' or '?');

    // Also '=': a value never holds another pair (a=b=c is two), so masking a value never nests.
    private static bool IsValueEnd(char c) => IsQuote(c) || c is ',' or ';' or '&' or '|' or ')' or ']' or '}' or '>' or '=';

    // Only placeholders and punctuation: no letter or digit outside <...>.
    private static bool IsMasked(ReadOnlySpan<char> text)
    {
        var inside = false;
        foreach (var c in text)
        {
            if (c == '<')
            {
                inside = true;
            }
            else if (c == '>')
            {
                inside = false;
            }
            else if (!inside && char.IsLetterOrDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    // A value that names something rather than varies (status=ok, method=GET, cache_miss): a short word of letters, with
    // - or _ inside, kept as it is.
    private static bool IsPlainWord(ReadOnlySpan<char> value)
    {
        if (value.Length is 0 or > MaxPlainValueLength || !char.IsLetter(value[0]) || !char.IsLetter(value[^1]))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!(char.IsLetter(c) || c is '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
