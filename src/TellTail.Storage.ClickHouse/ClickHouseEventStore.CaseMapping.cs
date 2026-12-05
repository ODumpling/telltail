using System.Collections;
using System.Globalization;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    // One row: every code point (U+0080 and up, without surrogates) whose lower-case form as ci_contains has it differs,
    // and that form. The server's own Unicode data decides, so it may know newer characters than ours. One row, built
    // from arrays rather than a table, so a profile limit or result filter can only drop all of it, never a part.
    private static readonly string CaseMappingSql =
        "SELECT arrayFilter((l, t) -> l != t, lowered, texts) AS changed, arrayFilter((c, l, t) -> l != t, codes, lowered, texts) AS changed_codes "
        + "FROM (SELECT arrayFilter(c -> c < 0xD800 OR c > 0xDFFF, arrayMap(c -> toUInt32(c), range(128, 1114112))) AS codes, "
        + "arrayMap(c -> multiIf("
        + "c < 0x800, char(bitOr(0xC0, bitShiftRight(c, 6)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "c < 0x10000, char(bitOr(0xE0, bitShiftRight(c, 12)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "char(bitOr(0xF0, bitShiftRight(c, 18)), bitOr(0x80, bitAnd(bitShiftRight(c, 12), 0x3F)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F)))"
        + $"), codes) AS texts, arrayMap(t -> {ClickHouseDialect.Lower("t")}, texts) AS lowered)";

    // How long the one read of the mapping may take before it is killed and reported as failed.
    private static readonly TimeSpan CaseMappingTimeout = TimeSpan.FromMinutes(1);

    private readonly Lock _caseMappingLock = new();
    private Task<CaseMapping>? _caseMapping;

    /// <summary>
    /// How this server lower-cases text for <c>ci_contains</c> (<c>lowerUTF8</c>, whose Unicode data comes with the
    /// server build). Read once, when first needed; a failed read is tried again next time. Fails with an
    /// <see cref="InvalidOperationException"/> whose message is for the server log (it may name the server).
    /// </summary>
    public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default)
    {
        Task<CaseMapping> read;
        lock (_caseMappingLock)
        {
            if (_caseMapping is null || _caseMapping.IsFaulted || _caseMapping.IsCanceled)
            {
                // Not tied to one caller's cancellation: others may be waiting for it too.
                _caseMapping = ReadCaseMappingAsync();
            }

            read = _caseMapping;
        }

        return read.WaitAsync(cancellationToken);
    }

    private async Task<CaseMapping> ReadCaseMappingAsync()
    {
        using var timeout = new CancellationTokenSource(CaseMappingTimeout);
        var read = ReadAsync(CaseMappingSql, null, async reader =>
        {
            if (!await reader.ReadAsync(timeout.Token))
            {
                throw new InvalidDataException("The server returned no row.");
            }

            var changed = (IList)reader.GetValue(0);
            var codes = (IList)reader.GetValue(1);
            if (changed.Count != codes.Count || await reader.ReadAsync(timeout.Token))
            {
                throw new InvalidDataException("The server returned an unexpected result.");
            }

            var lower = new Dictionary<int, string>(codes.Count);
            for (var i = 0; i < codes.Count; i++)
            {
                lower[Convert.ToInt32(codes[i], CultureInfo.InvariantCulture)] = (string)changed[i]!;
            }

            // Every lowerUTF8 lower-cases Ä; a mapping without it isn't the server's.
            return lower.GetValueOrDefault('Ä') == "ä" ? lower : throw new InvalidDataException("The server returned an unexpected result.");
        }, timeout.Token);

        try
        {
            // The deadline also bounds a response body that stalls: the reader may not watch the token while it waits for
            // bytes. The query is killed on the server either way; a read left behind then ends on its own.
            return CaseMapping.FromCodePoints(await read.WaitAsync(timeout.Token));
        }
        catch (Exception ex)
        {
            _ = read.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var reason = ex is OperationCanceledException && timeout.IsCancellationRequested
                ? $"it took longer than {CaseMappingTimeout.TotalSeconds:0} s"
                : ex.Message;
            throw new InvalidOperationException($"Couldn't read how ClickHouse lower-cases text (for ci_contains): {reason}", ex);
        }
    }
}
