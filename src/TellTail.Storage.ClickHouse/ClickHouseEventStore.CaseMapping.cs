using System.Collections;
using System.Diagnostics;
using System.Globalization;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    /// <summary>The hash of <c>word_codes</c> (<see cref="CaseMappingCodes"/>) as <see cref="CaseMapping.WordsKey"/> has it: <c>words</c>.</summary>
    internal const string CaseMappingWords =
        "substring(lower(hex(SHA256(arrayStringConcat(arrayMap(c -> concat(toString(c), ','), word_codes))))), 1, 32) AS words";

    /// <summary>
    /// One row of the code points from U+0080 (<c>codes</c>, without surrogates), each as text (<c>texts</c>), lower- and
    /// upper-cased (<c>lowered</c>, <c>uppered</c>), and those <c>search</c> reads as part of a word (<c>word_codes</c>).
    /// </summary>
    internal static readonly string CaseMappingCodes =
        "(SELECT arrayFilter(c -> c < 0xD800 OR c > 0xDFFF, arrayMap(c -> toUInt32(c), range(128, 1114112))) AS codes, "
        + "arrayMap(c -> multiIf("
        + "c < 0x800, char(bitOr(0xC0, bitShiftRight(c, 6)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "c < 0x10000, char(bitOr(0xE0, bitShiftRight(c, 12)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "char(bitOr(0xF0, bitShiftRight(c, 18)), bitOr(0x80, bitAnd(bitShiftRight(c, 12), 0x3F)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F)))"
        + $"), codes) AS texts, arrayMap(t -> {ClickHouseDialect.Lower("t")}, texts) AS lowered, arrayMap(t -> {ClickHouseDialect.Upper("t")}, texts) AS uppered, "
        + $"arrayFilter((c, t) -> NOT match(t, '{SearchQuery.Separators.Replace("\\", "\\\\", StringComparison.Ordinal)}'), codes, texts) AS word_codes)";

    // One row: every code point (U+0080 and up, without surrogates) whose lower-case form (as ci_contains and lower() have
    // it) differs, and that form; then the same for the upper-case form (upper()). The server's own Unicode data
    // decides, so it may know newer characters than ours. Then the code points search reads as part of a word (those
    // its regular expressions don't take for a separator, as ClickHouseDialect.SearchWords splits words), hashed on the
    // server as CaseMapping.WordsKey hashes them (CaseMappingWords), and whether é is one. One row, built from arrays
    // rather than a table, so a profile limit or result filter can only drop all of it, never a part.
    private static readonly string CaseMappingSql =
        "SELECT arrayFilter((l, t) -> l != t, lowered, texts) AS changed, arrayFilter((c, l, t) -> l != t, codes, lowered, texts) AS changed_codes, "
        + "arrayFilter((u, t) -> u != t, uppered, texts) AS upper_changed, arrayFilter((c, u, t) -> u != t, codes, uppered, texts) AS upper_codes, "
        + $"{CaseMappingWords}, has(word_codes, 233) AS e_is_word FROM {CaseMappingCodes}";

    private readonly Lock _caseMappingLock = new();
    private Task<CaseMapping>? _caseMapping;
    private long _caseMappingFailedAt;

    /// <summary>How long the one read of the mapping may take before it is killed and reported as failed.</summary>
    internal TimeSpan CaseMappingTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a failed read is reported again before the next one starts: a server that can't answer it isn't asked
    /// again by every viewer. And how long a mapping just read is what the server says now
    /// (<see cref="CaseMappingNowAsync"/>).
    /// </summary>
    internal TimeSpan CaseMappingRetryAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a mapping read is used before it is read again in the background (it is used meanwhile): an upgraded
    /// server's Unicode data reaches every node within this, without a restart. A mapping read again with the same
    /// <see cref="CaseMapping.Key"/> stays the one returned.
    /// </summary>
    internal TimeSpan CaseMappingRefreshAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Reads the mapping from the server (tests read another).</summary>
    internal Func<Task<CaseMapping>>? ReadCaseMapping { get; set; }

    // The read again of a mapping in use, while one runs (why it failed, if it did), and why the last one failed; when a
    // mapping was last read, or a read again failed (when the next one starts in the background); when one was last
    // read (what the server says now).
    private Task<InvalidOperationException?>? _caseMappingRefresh;
    private InvalidOperationException? _caseMappingRefreshFailure;
    private long _caseMappingReadAt;
    private long _caseMappingFreshAt;

    /// <summary>The read again of the mapping, while one runs (for tests).</summary>
    internal Task? CaseMappingRefresh
    {
        get
        {
            lock (_caseMappingLock)
            {
                return _caseMappingRefresh;
            }
        }
    }

    /// <summary>
    /// How this server changes case for <c>ci_contains</c>, <c>lower()</c> and <c>upper()</c> (<c>lowerUTF8</c> and
    /// <c>upperUTF8</c>, whose Unicode data comes with the server build). Read when first needed, and again in the
    /// background every <see cref="CaseMappingRefreshAfter"/> (an upgraded server may change case otherwise, and with it
    /// <see cref="CaseMapping.Key"/>); a failed first read is tried again after 30 s. Fails with an
    /// <see cref="InvalidOperationException"/> whose message is for the server log (it may name the server).
    /// </summary>
    public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default)
    {
        Task<CaseMapping> read;
        lock (_caseMappingLock)
        {
            if (_caseMapping is { IsCompletedSuccessfully: true } && _caseMappingRefresh is null
                && Stopwatch.GetElapsedTime(Interlocked.Read(ref _caseMappingReadAt)) >= CaseMappingRefreshAfter)
            {
                StartRefresh();
            }

            // (A read fails with an exception, never canceled; IsCanceled is a guard.)
            if (_caseMapping is null
                || (_caseMapping.IsFaulted || _caseMapping.IsCanceled) && Stopwatch.GetElapsedTime(Interlocked.Read(ref _caseMappingFailedAt)) >= CaseMappingRetryAfter)
            {
                // Not tied to one caller's cancellation: others may be waiting for it too. On the thread pool, so a
                // read that blocks before its first await doesn't hold the lock, and without the caller's execution
                // context (its trace and logging scopes), since every caller shares it.
                // (When the flow is already suppressed, SuppressFlow returns a control whose Dispose does nothing.)
                using (ExecutionContext.SuppressFlow())
                {
                    _caseMapping = Task.Run(FirstReadAsync, CancellationToken.None);
                }
            }

            read = _caseMapping;
        }

        return read.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// <see cref="CaseMappingAsync"/>, read again first unless it was read in the last
    /// <see cref="CaseMappingRetryAfter"/> (joining a read again that runs): what is about to start afresh because the
    /// mapping changed isn't decided on one this node has kept since before an upgrade. Fails as
    /// <see cref="CaseMappingAsync"/> does, and when the read again fails (as it does again until
    /// <see cref="CaseMappingRetryAfter"/> has passed).
    /// </summary>
    public async Task<CaseMapping> CaseMappingNowAsync(CancellationToken cancellationToken = default)
    {
        Task<InvalidOperationException?> refresh;
        lock (_caseMappingLock)
        {
            if (_caseMapping is not { IsCompletedSuccessfully: true } current)
            {
                refresh = Task.FromResult<InvalidOperationException?>(null);
            }
            else if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _caseMappingFreshAt)) < CaseMappingRetryAfter)
            {
                return current.Result;
            }
            else if (_caseMappingRefresh is null && _caseMappingRefreshFailure is { } failed
                && Stopwatch.GetElapsedTime(Interlocked.Read(ref _caseMappingFailedAt)) < CaseMappingRetryAfter)
            {
                refresh = Task.FromResult<InvalidOperationException?>(failed);
            }
            else
            {
                refresh = _caseMappingRefresh ?? StartRefresh();
            }
        }

        return await refresh.WaitAsync(cancellationToken) is { } failure
            ? throw new InvalidOperationException(failure.Message, failure)
            : await CaseMappingAsync(cancellationToken);
    }

    // Under the lock.
    private Task<InvalidOperationException?> StartRefresh()
    {
        using (ExecutionContext.SuppressFlow())
        {
            return _caseMappingRefresh = Task.Run(RefreshCaseMappingAsync, CancellationToken.None);
        }
    }

    // The first read, or one after a failure: when it was read goes with it.
    private async Task<CaseMapping> FirstReadAsync()
    {
        var mapping = await ReadCaseMappingAsync();
        var now = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _caseMappingReadAt, now);
        Interlocked.Exchange(ref _caseMappingFreshAt, now);
        return mapping;
    }

    // Reads the mapping in use again: another one (another Key) replaces it; the same, or a failed read, leaves it. When it
    // was read is set with it, under the lock, so what asks for the mapping now never gets the one it replaces.
    private async Task<InvalidOperationException?> RefreshCaseMappingAsync()
    {
        (CaseMapping? fresh, InvalidOperationException? failure) = (null, null);
        try
        {
            fresh = await ReadCaseMappingAsync();
        }
        catch (InvalidOperationException ex)
        {
            // Tried again after the refresh interval; the mapping in use stays.
            failure = ex;
        }

        lock (_caseMappingLock)
        {
            if (fresh is not null && _caseMapping is { IsCompletedSuccessfully: true } current && current.Result.Key != fresh.Key)
            {
                _caseMapping = Task.FromResult(fresh);
            }

            var now = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _caseMappingReadAt, now);
            if (fresh is not null)
            {
                Interlocked.Exchange(ref _caseMappingFreshAt, now);
            }

            (_caseMappingRefresh, _caseMappingRefreshFailure) = (null, failure);
        }

        return failure;
    }

    // Fails only with an InvalidOperationException (a read that fails otherwise, as one read in a test may, too), when it
    // failed noted.
    private async Task<CaseMapping> ReadCaseMappingAsync()
    {
        try
        {
            return await (ReadCaseMapping ?? ReadFromServerAsync)();
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _caseMappingFailedAt, Stopwatch.GetTimestamp());
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _caseMappingFailedAt, Stopwatch.GetTimestamp());
            throw new InvalidOperationException($"Couldn't read how ClickHouse changes case (for ci_contains, lower() and upper()): {ex.Message}", ex);
        }
    }

    private async Task<CaseMapping> ReadFromServerAsync()
    {
        using var timeout = new CancellationTokenSource(CaseMappingTimeout);
        // Kept apart from the source, which is disposed once this method returns while a read left behind may still run.
        var token = timeout.Token;
        // Its own task: the driver blocks while it reads the body (until the deadline, if the body stalls) before
        // handing back a task, and the deadline below must already be waiting by then.
        var read = Task.Run(() => ReadAsync(CaseMappingSql, null, async reader =>
        {
            if (!await reader.ReadAsync(token))
            {
                throw new InvalidDataException("The server returned no row.");
            }

            var lower = Mapping((IList)reader.GetValue(0), (IList)reader.GetValue(1));
            var upper = Mapping((IList)reader.GetValue(2), (IList)reader.GetValue(3));
            var (words, eIsWord) = (reader.GetString(4), Convert.ToBoolean(reader.GetValue(5), CultureInfo.InvariantCulture));
            if (await reader.ReadAsync(token))
            {
                throw new InvalidDataException("The server returned an unexpected result.");
            }

            // Every lowerUTF8 lower-cases Ä, and upperUTF8 upper-cases ä, and é is part of a word; a mapping without them
            // isn't the server's.
            return lower.GetValueOrDefault('Ä') == "ä" && upper.GetValueOrDefault('ä') == "Ä" && eIsWord && words.Length == 32
                ? (lower, upper, words)
                : throw new InvalidDataException("The server returned an unexpected result.");

            static Dictionary<int, string> Mapping(IList changed, IList codes)
            {
                if (changed.Count != codes.Count)
                {
                    throw new InvalidDataException("The server returned an unexpected result.");
                }

                var mapping = new Dictionary<int, string>(codes.Count);
                for (var i = 0; i < codes.Count; i++)
                {
                    mapping[Convert.ToInt32(codes[i], CultureInfo.InvariantCulture)] = (string)changed[i]!;
                }

                return mapping;
            }
        }, token), CancellationToken.None);

        try
        {
            // The deadline bounds the wait and ends the read: the query is killed on the server, and a body that has
            // stalled is read with the token (ClickHouseHttp), so the read fails and its connection closes.
            var (lower, upper, words) = await read.WaitAsync(token);
            return CaseMapping.FromCodePoints("clickhouse", lower, upper, words);
        }
        catch (Exception ex)
        {
            _ = read.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var reason = ex is OperationCanceledException && token.IsCancellationRequested
                ? $"it took longer than {CaseMappingTimeout.TotalSeconds:0.#} s"
                : ex.Message;
            throw new InvalidOperationException($"Couldn't read how ClickHouse changes case (for ci_contains, lower() and upper()): {reason}", ex);
        }
    }
}
