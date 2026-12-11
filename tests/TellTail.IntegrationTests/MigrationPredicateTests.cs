using TellTail.Migration.Events;

namespace TellTail.IntegrationTests;

/// <summary>
/// The SQL of the event migration's attribute rewrites (<see cref="ClickHouseMigration.AttributesToFix"/>, #327) and of
/// the statement the docs give for data an earlier build migrated, checked without ClickHouse: each is well formed, and
/// the statement tells the numbers to rewrite with the migration's own conditions.
/// </summary>
public sealed class MigrationPredicateTests
{
    private const string Docs = "docs-site/reference/configuration.md";

    // The statement the docs give (Supported ClickHouse versions), on one line.
    private static string DocumentedUpdate()
    {
        var docs = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, Docs));
        var start = docs.IndexOf("ALTER TABLE events UPDATE", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No ALTER TABLE events UPDATE in {Docs}.");
        return docs[start..docs.IndexOf('\n', start)].Trim();
    }

    public static TheoryData<string> Statements() => new()
    {
        ClickHouseMigration.AttributesToFix,
        ClickHouseMigration.BeyondDouble,
        DocumentedUpdate(),
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public void Parentheses_and_brackets_balance_outside_string_literals(string sql)
    {
        var open = new Stack<(char Bracket, int At)>();
        for (var i = 0; i < sql.Length; i++)
        {
            switch (sql[i])
            {
                case '\'':
                    // A literal: \ escapes the next character, '' is a quote.
                    for (i++; i < sql.Length; i++)
                    {
                        if (sql[i] == '\\')
                        {
                            i++;
                        }
                        else if (sql[i] == '\'')
                        {
                            if (i + 1 < sql.Length && sql[i + 1] == '\'')
                            {
                                i++;
                            }
                            else
                            {
                                break;
                            }
                        }
                    }

                    Assert.True(i < sql.Length, "A string literal isn't closed.");
                    break;
                case '(' or '[':
                    open.Push((sql[i], i));
                    break;
                case ')' or ']':
                    var expected = sql[i] == ')' ? '(' : '[';
                    Assert.True(open.Count > 0 && open.Peek().Bracket == expected, $"Unmatched '{sql[i]}' at {i}: …{Around(sql, i)}…");
                    open.Pop();
                    break;
            }
        }

        Assert.True(open.Count == 0, open.Count == 0 ? "" : $"Unclosed '{open.Peek().Bracket}' at {open.Peek().At}: …{Around(sql, open.Peek().At)}…");
    }

    [Fact]
    public void The_documented_update_tells_the_numbers_to_rewrite_as_the_migration_does()
    {
        var update = DocumentedUpdate();

        // The same conditions, over the statement's names: a number beyond the largest double (in the rewrite and in the
        // WHERE), an integer beyond 64 bits, and the pattern that picks the rows that may hold one.
        var beyond = Renamed(ClickHouseMigration.BeyondDouble);
        Assert.Equal(2, Occurrences(update, beyond));
        Assert.Equal(2, Occurrences(update, Renamed(Between(ClickHouseMigration.AttributesToFix, "match(tql_n, '^-?[0-9]{19,}$')", "isNull(toUInt64OrNull(tql_n)))"))));
        var pattern = Between(ClickHouseMigration.AttributesToFix, "match(attributes, ", "')");
        Assert.Contains(pattern, update, StringComparison.Ordinal);
        Assert.Contains(ClickHouseMigration.BeyondDouble, ClickHouseMigration.AttributesToFix, StringComparison.Ordinal);
    }

    // The migration's lambda names as the statement names them.
    private static string Renamed(string sql) => sql
        .Replace("tql_n", "t", StringComparison.Ordinal)
        .Replace("tql_p", "p", StringComparison.Ordinal)
        .Replace("tql_d", "d", StringComparison.Ordinal)
        .Replace("tql_e", "x", StringComparison.Ordinal);

    private static int Occurrences(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    // From the start of `from` in text to the end of the first `to` after it.
    private static string Between(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"No {from}");
        var end = text.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        Assert.True(end >= 0, $"No {to} after {from}");
        return text[start..(end + to.Length)];
    }

    private static string Around(string sql, int at) => sql[Math.Max(0, at - 60)..Math.Min(sql.Length, at + 20)];
}
