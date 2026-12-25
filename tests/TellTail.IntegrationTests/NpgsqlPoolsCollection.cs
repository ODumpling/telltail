namespace TellTail.IntegrationTests;

/// <summary>
/// Test classes that clear every Postgres connection pool in the process (<c>NpgsqlConnection.ClearAllPools</c>) or count
/// on a running server's pooled connections staying open (an adoption refused while an install uses its database): run
/// one at a time, so one class's clearing never closes another's connections mid-test.
/// </summary>
[CollectionDefinition(Name)]
public sealed class NpgsqlPoolsCollection
{
    public const string Name = "Npgsql pools";
}
