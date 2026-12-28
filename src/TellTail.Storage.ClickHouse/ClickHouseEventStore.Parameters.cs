using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    // Whether reads in this async flow pack every value they can (PackAllParameters).
    private static readonly AsyncLocal<bool> PackEverything = new();

    // The prefixes reads here translate with (Translated).
    private static readonly string[] TranslatedPrefixes = ["tql", "scope", "escope", "sscope"];

    /// <summary>
    /// Has the reads started from the calling async flow (its callees, until the calling async method returns) pack
    /// every value they can into arrays (<see cref="ClickHouseParameters.Pack"/>), however few: for tests, so the SQL that
    /// reads packed values runs everywhere it can be placed.
    /// </summary>
    internal static void PackAllParameters() => PackEverything.Value = true;

    /// <summary>The most parameters a read of this store sends as they are (<see cref="ParameterBudget(ClickHouseClientSettings, IDictionary{string, object})"/>).</summary>
    internal int ParameterBudget() => ParameterBudget(_client.Settings, ReadSettings());

    /// <summary>
    /// The most parameters a read of this store with its own <paramref name="settings"/> (as sent, such as a query's spill
    /// settings) sends as they are: fewer than <see cref="ParameterBudget()"/> by each of them the read settings lack.
    /// </summary>
    internal int ParameterBudget(IReadOnlyDictionary<string, object> settings) => ParameterBudget(_client.Settings, ReadSettings(settings));

    /// <summary>
    /// The most parameters a read through a client on <paramref name="client"/> with <paramref name="settings"/> sends
    /// as they are, within the fields ClickHouse takes in a request (<see cref="ClickHouseParameters.MaxFields"/>): what
    /// is left of them after the driver's own (<see cref="ClickHouseParameters.DriverFields"/>), one per setting the
    /// connection string (<c>set_...</c>) and the read set between them (the driver sends each name once), and one per
    /// role the connection string names (<c>Roles</c>, #327).
    /// </summary>
    internal static int ParameterBudget(ClickHouseClientSettings client, IDictionary<string, object> settings) =>
        ClickHouseParameters.MaxFields - ClickHouseParameters.DriverFields
        - client.CustomSettings.Keys.Union(settings.Keys, StringComparer.Ordinal).Count()
        - client.Roles.Count;

    /// <summary>
    /// <paramref name="sql"/> and <paramref name="parameters"/> with at most <paramref name="budget"/> parameters
    /// (<see cref="ParameterBudget(ClickHouseClientSettings, IDictionary{string, object})"/>): past it, values the
    /// translator bound are packed into arrays (#327). The store's own parameters (time bounds, limits, names) are few,
    /// and always sent as they are.
    /// </summary>
    internal static (string Sql, ClickHouseParameterCollection? Parameters) WithinFieldLimit(
        string sql, ClickHouseParameterCollection? parameters, int budget)
    {
        var max = PackEverything.Value ? 0 : budget;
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

    // A parameter the translator bound: a prefix reads here translate with (the default, tql, or that of a caller's scope:
    // a policy's filter can bind as many values as a query, council r4 of #433) and a counter.
    private static bool Translated(string name) =>
        TranslatedPrefixes.Any(p => name.Length > p.Length && name.StartsWith(p, StringComparison.Ordinal) && name.AsSpan(p.Length).IndexOfAnyExceptInRange('0', '9') < 0);
}
