using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    // Whether reads in this async flow pack every value they can (PackAllParameters).
    private static readonly AsyncLocal<bool> PackEverything = new();

    /// <summary>
    /// Has the reads started from the calling async flow (its callees, until the calling async method returns) pack
    /// every value they can into arrays (<see cref="ClickHouseParameters.Pack"/>), however few: for tests, so the SQL that
    /// reads packed values runs everywhere it can be placed.
    /// </summary>
    internal static void PackAllParameters() => PackEverything.Value = true;

    /// <summary>
    /// <paramref name="sql"/> and <paramref name="parameters"/> within the fields ClickHouse takes in a request
    /// (<see cref="ClickHouseParameters.MaxFields"/>) beside the driver's own and the read's <paramref name="settings"/>:
    /// past them, values the translator bound are packed into arrays (#327). The store's own parameters (time bounds,
    /// limits, names) are few, and always sent as they are.
    /// </summary>
    internal static (string Sql, ClickHouseParameterCollection? Parameters) WithinFieldLimit(
        string sql, ClickHouseParameterCollection? parameters, int settings)
    {
        var max = PackEverything.Value ? 0 : ClickHouseParameters.MaxFields - ClickHouseParameters.DriverFields - settings;
        if (parameters is null || parameters.Count <= max)
        {
            return (sql, parameters);
        }

        var packed = ClickHouseParameters.Pack(
            sql, [.. parameters.Cast<ClickHouseDbParameter>().Select(p => new SqlParameter(p.ParameterName, p.Value))], max, Translated);
        var result = new ClickHouseParameterCollection();
        foreach (var parameter in packed.Parameters)
        {
            result.AddParameter(parameter.Name, parameter.Value);
        }

        return (packed.Sql, result);
    }

    // A parameter the translator bound: its prefix (every read here translates with the default, tql) and a counter.
    private static bool Translated(string name) =>
        name.Length > 3 && name.StartsWith("tql", StringComparison.Ordinal) && name.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0;
}
