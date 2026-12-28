using System.Collections;
using System.Diagnostics;
using System.Globalization;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    // One row: every code point (U+0080 and up, without surrogates) whose lower-case form (as ci_contains and lower() have
    // it) differs, and that form; then the same for the upper-case form (upper()). The server's own Unicode data
    // decides, so it may know newer characters than ours. Then the code points search reads as part of a word (those
    // its regular expressions don't take for a separator, as ClickHouseDialect.SearchWords splits words). One row, built
    // from arrays rather than a table, so a profile limit or result filter can only drop all of it, never a part.
    private static readonly string CaseMappingSql =
        "SELECT arrayFilter((l, t) -> l != t, lowered, texts) AS changed, arrayFilter((c, l, t) -> l != t, codes, lowered, texts) AS changed_codes, "
        + "arrayFilter((u, t) -> u != t, uppered, texts) AS upper_changed, arrayFilter((c, u, t) -> u != t, codes, uppered, texts) AS upper_codes, "
        + $"arrayFilter((c, t) -> NOT match(t, '{SearchQuery.Separators.Replace("\\", "\\\\", StringComparison.Ordinal)}'), codes, texts) AS words "
        + "FROM (SELECT arrayFilter(c -> c < 0xD800 OR c > 0xDFFF, arrayMap(c -> toUInt32(c), range(128, 1114112))) AS codes, "
        + "arrayMap(c -> multiIf("
        + "c < 0x800, char(bitOr(0xC0, bitShiftRight(c, 6)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "c < 0x10000, char(bitOr(0xE0, bitShiftRight(c, 12)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "char(bitOr(0xF0, bitShiftRight(c, 18)), bitOr(0x80, bitAnd(bitShiftRight(c, 12), 0x3F)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F)))"
        + $"), codes) AS texts, arrayMap(t -> {ClickHouseDialect.Lower("t")}, texts) AS lowered, arrayMap(t -> {ClickHouseDialect.Upper("t")}, texts) AS uppered)";

    private readonly Lock _caseMappingLock = new();
    private Task<CaseMapping>? _caseMapping;
    private long _caseMappingFailedAt;

    /// <summary>How long the one read of the mapping may take before it is killed and reported as failed.</summary>
    internal TimeSpan CaseMappingTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a failed read is reported again before the next one starts: a server that can't answer it isn't asked
    /// again by every viewer.
    /// </summary>
    internal TimeSpan CaseMappingRetryAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a mapping read is used before it is read again in the background (it is used meanwhile): an upgraded
    /// server's Unicode data reaches every node within this, without a restart. A mapping read again with the same
    /// <see cref="CaseMapping.Key"/> stays the one returned.
    /// </summary>
    internal TimeSpan CaseMappingRefreshAfter { get; set; } = TimeSpan.FromMinutes(10);

    // The background read again of a mapping in use, while one runs; when the one in use was read.
    private Task? _caseMappingRefresh;
    private long _caseMappingReadAt;

    /// <summary>The background read again of the mapping, while one runs (for tests).</summary>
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
                using (ExecutionContext.SuppressFlow())
                {
                    _caseMappingRefresh = Task.Run(RefreshCaseMappingAsync, CancellationToken.None);
                }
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
                    _caseMapping = Task.Run(ReadCaseMappingAsync, CancellationToken.None);
                }
            }

            read = _caseMapping;
        }

        return read.WaitAsync(cancellationToken);
    }

    // Reads the mapping in use again: another one (another Key) replaces it; the same, or a failed read, leaves it.
    private async Task RefreshCaseMappingAsync()
    {
        CaseMapping? fresh = null;
        try
        {
            fresh = await ReadCaseMappingAsync();
        }
        catch (InvalidOperationException)
        {
            // Tried again after the refresh interval; the mapping in use stays.
        }

        lock (_caseMappingLock)
        {
            if (fresh is not null && _caseMapping is { IsCompletedSuccessfully: true } current && current.Result.Key != fresh.Key)
            {
                _caseMapping = Task.FromResult(fresh);
            }

            Interlocked.Exchange(ref _caseMappingReadAt, Stopwatch.GetTimestamp());
            _caseMappingRefresh = null;
        }
    }

    private async Task<CaseMapping> ReadCaseMappingAsync()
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
            var words = ((IList)reader.GetValue(4)).Cast<object>().Select(c => Convert.ToInt32(c, CultureInfo.InvariantCulture)).ToList();
            if (await reader.ReadAsync(token))
            {
                throw new InvalidDataException("The server returned an unexpected result.");
            }

            // Every lowerUTF8 lower-cases Ä, and upperUTF8 upper-cases ä, and é is part of a word; a mapping without them
            // isn't the server's.
            return lower.GetValueOrDefault('Ä') == "ä" && upper.GetValueOrDefault('ä') == "Ä" && words.Contains('é')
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
            Interlocked.Exchange(ref _caseMappingReadAt, Stopwatch.GetTimestamp());
            return CaseMapping.FromCodePoints("clickhouse", lower, upper, words);
        }
        catch (Exception ex)
        {
            _ = read.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            Interlocked.Exchange(ref _caseMappingFailedAt, Stopwatch.GetTimestamp());
            var reason = ex is OperationCanceledException && token.IsCancellationRequested
                ? $"it took longer than {CaseMappingTimeout.TotalSeconds:0.#} s"
                : ex.Message;
            throw new InvalidOperationException($"Couldn't read how ClickHouse changes case (for ci_contains, lower() and upper()): {reason}", ex);
        }
    }
}
