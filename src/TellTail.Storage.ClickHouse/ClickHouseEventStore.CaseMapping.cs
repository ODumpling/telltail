using System.Globalization;
using ClickHouse.Driver;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    // Every code point (U+0080 and up, without surrogates) as UTF-8, and its lower-case form as ci_contains has it,
    // where the two differ. The server's own Unicode data decides, so it may know newer characters than ours.
    private static readonly string CaseMappingSql =
        "SELECT c, lowered FROM (SELECT toUInt32(number) AS c, multiIf("
        + "c < 0x800, char(bitOr(0xC0, bitShiftRight(c, 6)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "c < 0x10000, char(bitOr(0xE0, bitShiftRight(c, 12)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "char(bitOr(0xF0, bitShiftRight(c, 18)), bitOr(0x80, bitAnd(bitShiftRight(c, 12), 0x3F)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F)))"
        + $") AS text, {ClickHouseDialect.Lower("text")} AS lowered FROM numbers(128, 1114112 - 128) WHERE c < 0xD800 OR c > 0xDFFF) "
        + "WHERE lowered != text ORDER BY c";

    /// <summary>
    /// How this server lower-cases text for <c>ci_contains</c> (<c>lowerUTF8</c>, whose Unicode data comes with the
    /// server build), read when the store opens.
    /// </summary>
    public CaseMapping CaseMapping { get; }

    private static async Task<CaseMapping> ReadCaseMappingAsync(ClickHouseClient client, CancellationToken cancellationToken)
    {
        var lower = new Dictionary<int, string>();
        using var reader = await client.ExecuteReaderAsync(CaseMappingSql, null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lower[Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture)] = reader.GetString(1);
        }

        return CaseMapping.FromCodePoints(lower);
    }
}
