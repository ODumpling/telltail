using System.Diagnostics;
using System.Text.Json;
using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Piped queries (<c>filter | stage | ...</c>): parsing, printing, columns, errors, limits and SQL on both dialects.</summary>
public sealed class PipelineTests
{
    private static QueryLookups Owners() => new QueryLookups()
        .Add("owners", ["service", "team", "tier"], [["api", "core", "1"], ["web", "", "2"], ["api", "dup", "3"], ["", "nobody", "4"], ["db"]]);

    [Theory]
    [InlineData("| stats count(*)", "| stats count(*)")]
    [InlineData("@Level = 'Error' | stats count(*) by @Service", "(@Level = 'Error') | stats count(*) by @Service")]
    [InlineData("'timeout' |stats COUNT(*) as n BY time(5m) AS t", "(@Message ci_contains 'timeout') | stats count(*) as n by time(5m) as t")]
    [InlineData(
        "@Level = 'Error' | parse @Message 'took (\\d+)ms' as ms | eval n = to_number(ms) | stats avg(n) as avg_ms by @Service | where avg_ms > 100 | sort avg_ms desc | limit 10",
        "(@Level = 'Error') | parse @Message 'took (\\d+)ms' as ms | eval n = to_number(ms) | stats avg(n) as avg_ms by @Service | where (avg_ms > 100) | sort avg_ms desc | limit 10")]
    [InlineData("| eval kb = Bytes / 1024, mb = kb / 1024 | where mb > 1 and kb < 5", "| eval kb = Bytes / 1024, mb = kb / 1024 | where ((mb > 1) and (kb < 5))")]
    [InlineData("| eval x = if a > 1 then 'big' else 'small', y = 1 | sort x asc, y desc", "| eval x = if (a > 1) then 'big' else 'small', y = 1 | sort x, y desc")]
    [InlineData("| parse @Message '^(\\w+) (\\w+)' as `first word`, second | fields `first word`, second as s", "| parse @Message '^(\\w+) (\\w+)' as `first word`, second | fields `first word`, second as s")]
    [InlineData("| parse lower(@Message) 'id=[0-9]+' as id", "| parse lower(@Message) 'id=[0-9]+' as id")]
    [InlineData("| lookup owners on service = @Service | stats count(*) by team", "| lookup owners on service = @Service | stats count(*) by team")]
    [InlineData("| lookup 'owners' on `service` = @Service", "| lookup owners on service = @Service")]
    [InlineData("| lookup owners on service = StatusCode", "| lookup owners on service = to_text(StatusCode)")]
    [InlineData("| lookup owners on service = to_text(StatusCode)", "| lookup owners on service = to_text(StatusCode)")]
    [InlineData("| lookup owners on service = Bytes / 1024 CI", "| lookup owners on service = to_text(Bytes / 1024) ci")]
    [InlineData("| lookup owners on service = @Service ci | where team = 'core'", "| lookup owners on service = @Service ci | where (team = 'core')")]
    [InlineData("| eval s = lower(@Service) | lookup owners on service = s ci", "| eval s = lower(@Service) | lookup owners on service = s ci")]
    [InlineData("| eval c = Code | lookup owners on service = c", "| eval c = Code | lookup owners on service = to_text(c)")]
    [InlineData("| lookup owners on service = if @Level = 'Error' then Code else Bytes", "| lookup owners on service = to_text(if (@Level = 'Error') then Code else Bytes)")]
    [InlineData("| lookup owners on service = if @Level = 'Error' then Code else @Service", "| lookup owners on service = if (@Level = 'Error') then Code else @Service")]
    [InlineData("| eval ci = @Service | lookup owners on service = ci ci", "| eval ci = @Service | lookup owners on service = ci ci")]
    [InlineData("| stats count(*), sum(Bytes) by Http.Route, $route | where Http.Route = '/' and sum(Bytes) > 0", "| stats count(*), sum(Bytes) by Http.Route, $route | where ((Http.Route = '/') and (sum(Bytes) > 0))")]
    [InlineData("| stats count(*) by time(1h) | sort time(1h) desc | limit 3 | limit 5", "| stats count(*) by time(1h) | sort time(1h) desc | limit 3 | limit 5")]
    [InlineData("| stats count(*) as n by @Level | eval share = n / 100 | fields @Level as level, share", "| stats count(*) as n by @Level | eval share = n / 100 | fields @Level as level, share")]
    [InlineData("| fields @Timestamp, @Id, Http.Route | sort Http.Route", "| fields @Timestamp, @Id, Http.Route | sort Http.Route")]
    [InlineData("| eval `if` = 1, `and` = 2 | where `if` = 1 and `and` = 2 | stats count(*) as `if` | where `if` > 0", "| eval `if` = 1, `and` = 2 | where ((`if` = 1) and (`and` = 2)) | stats count(*) as `if` | where (`if` > 0)")]
    [InlineData("| eval t = @Timestamp | eval t2 = t | eval h = hour_of_day(t2) | stats count(*) by h", "| eval t = @Timestamp | eval t2 = t | eval h = hour_of_day(t2) | stats count(*) by h")]
    [InlineData("| eval a = Http | eval b = a | eval t = typeof(b)", "| eval a = Http | eval b = a | eval t = typeof(b)")]
    [InlineData("| stats count(*) by Tags | eval t = typeof(Tags)", "| stats count(*) by Tags | eval t = typeof(Tags)")]
    [InlineData("| eval distinct = @Service | stats count(distinct), count(distinct distinct)", "| eval distinct = @Service | stats count(distinct), count(distinct distinct)")]
    [InlineData("| eval distinct = Elapsed | stats count(`distinct` - Elapsed), count(`distinct` + 1)", "| eval distinct = Elapsed | stats count(`distinct` - Elapsed), count(`distinct` + 1)")]
    [InlineData("| stats count(*) by @Level as l | where l >= 'warning' and 'Error' > l", "| stats count(*) by @Level as l | where ((l >= 'Warning') and (l < 'Error'))")]
    [InlineData(
        "@Level = 'Error' | stats count(*) as n by @Service, time(1h) | stats count(*) as busy_hours by @Service | where busy_hours > 3",
        "(@Level = 'Error') | stats count(*) as n by @Service, time(1h) | stats count(*) as busy_hours by @Service | where (busy_hours > 3)")]
    [InlineData("| stats count(*) by @Service | STATS avg(count(*)), max(count(*)) as top, percentile(count(*), 50)", "| stats count(*) by @Service | stats avg(count(*)), max(count(*)) as top, percentile(count(*), 50)")]
    [InlineData("| stats count(*) as n by time(1h) | stats max(n) as peak by time(1d) | sort time(1d) desc", "| stats count(*) as n by time(1h) | stats max(n) as peak by time(1d) | sort time(1d) desc")]
    [InlineData("| stats count(*) as n by @Service | sort n desc | limit 3 | stats sum(n) as top3 | stats count(*)", "| stats count(*) as n by @Service | sort n desc | limit 3 | stats sum(n) as top3 | stats count(*)")]
    [InlineData("| stats count(*) as n by Http.Route | eval k = n * 2 | stats count(distinct k), count(Http.Route) by Http.Route", "| stats count(*) as n by Http.Route | eval k = n * 2 | stats count(distinct k), count(Http.Route) by Http.Route")]
    [InlineData("| stats count(*) as n by @Service | stats count(*) by n / 10 as tens, n % 2 | where tens > 0", "| stats count(*) as n by @Service | stats count(*) by n / 10 as tens, n % 2 | where (tens > 0)")]
    [InlineData(
        "| stats last(@Message) by @Service | stats count(*) by last(@Message) | where last(@Message) <> 'x' | sort last(@Message) | stats count(distinct last(@Message)), max(count(*))",
        "| stats last(@Message) by @Service | stats count(*) by last(@Message) | where (last(@Message) != 'x') | sort last(@Message) | stats count(distinct last(@Message)), max(count(*))")]
    [InlineData(
        "| stats sum(Bytes) by @Service | stats count(*) by sum(Bytes) | stats max(count(*)) by sum(Bytes) | where sum(Bytes) > 0 and max(count(*)) > 1 | stats count(*) by max(count(*)) | where max(count(*)) > 2",
        "| stats sum(Bytes) by @Service | stats count(*) by sum(Bytes) | stats max(count(*)) by sum(Bytes) | where ((sum(Bytes) > 0) and (max(count(*)) > 1)) | stats count(*) by max(count(*)) | where (max(count(*)) > 2)")]
    [InlineData(
        "| eval b = Bytes | stats sum(Bytes), sum(b) by Bytes as Bytes, b as b | stats count(*) by sum(Bytes), sum(b), Bytes | fields sum(Bytes), sum(b), Bytes",
        "| eval b = Bytes | stats sum(Bytes), sum(b) by Bytes as Bytes, b as b | stats count(*) by sum(Bytes), sum(b), Bytes | fields sum(Bytes), sum(b), Bytes")]
    [InlineData(
        "| stats count(Status) by Status | eval Status = Status | fields Status as Status, count(Status) | stats count(*) by count(Status) | where count(Status) > 0",
        "| stats count(Status) by Status | eval Status = Status | fields Status as Status, count(Status) | stats count(*) by count(Status) | where (count(Status) > 0)")]
    [InlineData("| eval Status = 1 | eval Status = Status | stats sum(Status) by Status | stats count(*) by Status, sum(Status) | stats max(sum(Status))", "| eval Status = 1 | eval Status = Status | stats sum(Status) by Status | stats count(*) by Status, sum(Status) | stats max(sum(Status))")]
    [InlineData("| stats count(*) by time(1h) | stats count(time(1h)) by (time(1h)) | stats count(*) by count(time(1h)) | where count(time(1h)) > 0", "| stats count(*) by time(1h) | stats count(time(1h)) by (time(1h)) | stats count(*) by count(time(1h)) | where (count(time(1h)) > 0)")]
    [InlineData("| eval Bytes = 1 | eval Bytes = Bytes | stats sum(Bytes) by Bytes | stats count(*) by sum(Bytes) | where sum(Bytes) > 0", "| eval Bytes = 1 | eval Bytes = Bytes | stats sum(Bytes) by Bytes | stats count(*) by sum(Bytes) | where (sum(Bytes) > 0)")]
    public void Prints_back_as_it_parses(string tql, string canonical)
    {
        Assert.True(TqlParser.IsPipeline(tql));
        Assert.True(TqlParser.IsAggregate(tql));
        var query = TqlParser.ParseAggregate(tql, Computed, lookups: Owners());
        Assert.Equal(canonical, query.ToString());
        Assert.Equal(canonical, TqlParser.ParseAggregate(canonical, Computed, lookups: Owners()).ToString());
        Assert.Equal(canonical, TqlParser.ParseAggregate(query.ToQueryText(), Computed).ToString());
    }

    private static readonly ComputedFields Computed = new([("route", "Http.Route")]);

    [Theory]
    [InlineData("| eval kb = Bytes / 1024", "@Timestamp:time:group, @Level:string:group, @Message:string:group, kb:number:group")]
    [InlineData("| eval s = @Service | eval s = lower(s), t = 'x' | fields s, t, Http, @EventType", "s:string:group, t:string:group, Http:json:group, @EventType:number:group")]
    [InlineData("| stats count(*) as n, last(Http) by time(1m), @Service | eval rate = n / 60, label = 'x'", "time(1m):time:group, @Service:string:group, n:number:aggregate, last(Http):json:aggregate, rate:number:aggregate, label:string:group")]
    [InlineData("| lookup owners on service = @Service", "@Timestamp:time:group, @Level:string:group, @Message:string:group, team:string:group, tier:string:group")]
    [InlineData("| stats count(*) by Http.Route as route | fields count(*), route", "count(*):number:aggregate, route:json:group")]
    [InlineData("| stats count(*) by (Http.Route)", "Http.Route:json:group, count(*):number:aggregate")]
    [InlineData("| stats count(*) as n by @Service | eval y = n + 1, z = length(@Service)", "@Service:string:group, n:number:aggregate, y:number:aggregate, z:number:group")]
    [InlineData("| stats count(*) as n by @Service, Http.Route, @Level | stats sum(n) as total by Http.Route, @Level | eval x = total * 2, y = length(@Level)", "Http.Route:json:group, @Level:string:group, total:number:aggregate, x:number:aggregate, y:number:group")]
    [InlineData("| stats count(*) as n by time(1h) as t, @Service | stats max(n) by t, n % 2 as odd | stats count(*) by time(1d)", "time(1d):time:group, count(*):number:aggregate")]
    [InlineData("| stats count(*) as n by @Service | stats count(*), avg(n) | eval avg2 = avg(n)", "count(*):number:aggregate, avg(n):number:aggregate, avg2:number:aggregate")]
    public void Columns_are_named_and_typed(string tql, string columns) =>
        Assert.Equal(
            columns,
            string.Join(", ", TqlParser.ParseAggregate(tql, lookups: Owners()).Columns.Select(c => $"{c.Name}:{c.Type.ToString().ToLowerInvariant()}:{c.Kind.ToString().ToLowerInvariant()}")));

    // Sol r3: charts read a count's empty buckets as 0 and a time bucket's width from the column's text.
    [Fact]
    public void Columns_named_with_as_say_what_they_hold()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) as n, max(Bytes) by time(5m) as t, @Service, Http.Route as route | eval m = n, k = n * 2");

        Assert.Equal(
            ["t:time(5m)", "@Service:", "route:Http.Route", "n:count(*)", "max(Bytes):", "m:count(*)", "k:"],
            query.Columns.Select(c => $"{c.Name}:{c.Of}"));
        Assert.All(TqlParser.ParseAggregate("select count(*) group by time(5m)").Columns, c => Assert.Null(c.Of));
        Assert.Equal(
            """{"name":"n","type":"number","kind":"aggregate","of":"count(*)"}|{"name":"k","type":"number","kind":"aggregate"}""",
            string.Join('|', query.Columns.Where(c => c.Name is "n" or "k").Select(c => JsonSerializer.Serialize(c, new JsonSerializerOptions(JsonSerializerDefaults.Web)))));
    }

    [Theory]
    [InlineData("select count(*) | stats count(*)", "select queries can't be piped")]
    [InlineData("a = 1 |", "Query ends too early; expected a stage after |")]
    [InlineData("a = 1 | group by x", "Unexpected 'group'. Start each stage with where, eval")]
    [InlineData("a = 1) | stats count(*)", "Unmatched ')'")]
    [InlineData("(a = 1 | stats count(*))", "Expected ')' or and/or")]
    [InlineData("| stats count(*) | stats count(*) | stats count(*) | stats count(*) | stats count(*)", "Too many stats stages (over 4).")]
    [InlineData("| sort a | stats count(*)", "stats can't follow sort or limit")]
    [InlineData("| limit 3 | stats count(*) | stats count(*)", "stats can't follow sort or limit")]
    [InlineData("| stats count(*) by @Service | stats count(*) by @Level", "@Level isn't a column of the rows stats gives; name one of @Service, count(*)")]
    [InlineData("| stats count(*) as n by @Service | stats sum(n) | where n > 1", "n isn't a column of the rows stats gives; name one of sum(n)")]
    [InlineData("| stats count(*) by @Service | eval x = 1 | stats sum(x) | where x > 1", "x isn't a column of the rows stats gives; name one of sum(x)")]
    [InlineData("| stats count(*) by @Service | stats max(sum(Bytes))", "sum(Bytes) isn't a column of the rows stats gives")]
    [InlineData("| stats count(*) by @Service | stats first(@Service)", "first() and last() take events in time order; the rows of stats have none.")]
    [InlineData("| stats count(*) by @Service | stats count(*) | where last(@Service) = 'x'", "last(@Service) isn't a column of the rows stats gives; name one of count(*)")]
    [InlineData("| stats count(*) by @Service | stats count(*) by @Service | where max(Bytes) > 1", "max(Bytes) isn't a column of the rows stats gives; name one of @Service, count(*)")]
    [InlineData("| stats sum(Bytes) by @Service | stats count(*) by sum(Bytes) | where sum(Elapsed) > 1", "sum(Elapsed) isn't a column of the rows stats gives; name one of sum(Bytes), count(*)")]
    [InlineData(
        "| eval Status = 'a' | stats sum(if Status > 'warning' then 1 else 0), sum(if Status > 'Warning' then 1 else 0) by @Level as Status | stats count(*) by sum(if Status > 'warning' then 1 else 0), sum(if Status > 'Warning' then 1 else 0) | fields sum(if Status > 'warning' then 1 else 0)",
        "sum(if (Status > 'Warning') then 1 else 0) reads differently here than where its column was written")]
    [InlineData(
        "| stats sum(Bytes) by @Service | eval Bytes = 1 | stats count(*) by sum(Bytes), Bytes | where sum(Bytes) > 0",
        "sum(Bytes) reads differently here than where its column was written")]
    [InlineData(
        "| stats sum(Bytes) by @Service | eval Bytes = @Service | stats count(*) by sum(Bytes) | stats count(*) by sum(Bytes)",
        "sum(Bytes) reads differently here than where its column was written")]
    [InlineData(
        "| eval Status = 'a' | stats sum(if Status > 'warning' then 1 else 0), sum(if Status > 'Warning' then 1 else 0) by Status, @Level | eval Status = @Level | stats count(*) by sum(if Status > 'warning' then 1 else 0), sum(if Status > 'Warning' then 1 else 0) | fields sum(if Status > 'warning' then 1 else 0)",
        "sum(if (Status > 'Warning') then 1 else 0) reads differently here than where its column was written")]
    [InlineData(
        "| stats sum(if Status > 'Warning' then 1 else 0) by Status, @Level as l | eval Status = l | stats count(*) by sum(if Status > 'Warning' then 1 else 0) | where sum(if Status > 'warning' then 1 else 0) > 0",
        "reads differently here than where its column was written")]
    [InlineData(
        "| stats count(Status) by Status | eval Status = 'x' | stats count(*) by count(Status) | where count(Status) > 0",
        "count(Status) reads differently here than where its column was written")]
    [InlineData("| stats count(*) by @Service | where sum(@Service) > 1", "sum(@Service) isn't a column of the rows stats gives")]
    [InlineData(
        "| stats sum(Bytes) as Bytes by @Service | stats count(*) by Bytes | stats count(*) by max(Bytes)",
        "max(Bytes) isn't a column of the rows stats gives")]
    [InlineData("| stats last(@Message) by @Service | stats count(*) by last(@Message) | stats last(count(*))", "first() and last() take events in time order; the rows of stats have none.")]
    [InlineData("| stats count(*) by @Service | stats count(*) by time(1h)", "time() needs a time column: the stats before didn't group by time(...).")]
    [InlineData("| stats count(*) by time(1h), @Service | stats count(*) by @Service | stats count(*) by time(1d)", "time() needs a time column: the stats before didn't group by time(...).")]
    [InlineData("| stats count(*) by time(1h) | stats count(*) by time(90m)", "time(90m) isn't a whole number of the time(1h) buckets before it.")]
    [InlineData("| stats count(*) by time(1h) | stats count(*) by time(30m)", "time(30m) isn't a whole number of the time(1h) buckets before it.")]
    [InlineData("| stats count(*) by time(1h) as t | stats count(*) by t, time(1d)", "Group by one time(...) only.")]
    [InlineData("| stats count(*) by time(1h) as t | stats sum(t)", "t is a time bucket")]
    [InlineData("| stats count(*) by @Service | stats count(*) | lookup owners on service = 'x'", "lookup gives events fields from a lookup table, so it goes before stats")]
    [InlineData("| stats count(*) by @Service | stats count(*) | where 'x'", "A string on its own searches event messages")]
    [InlineData("| stats count(*) by @Service | where 'x' | stats count(*)", "A string on its own searches event messages")]
    [InlineData("| stats count(*) by @Service | limit 3 | where count(*) > 1 | stats count(*)", "where can't follow limit")]
    [InlineData("| stats count(*) by @Service | stats count(*) as n by @Service | limit 3 | sort n", "sort can't follow limit")]
    [InlineData("| stats count(*) by @Level as l | stats count(*) by l | where l >= 'Loud'", "l >= compares severity; use one of 'Verbose', 'Debug'")]
    [InlineData("| limit 5 | where a = 1", "where can't follow limit")]
    [InlineData("| limit 5 | sort a", "sort can't follow limit")]
    [InlineData("| stats count(*) by @Service | where @Level = 'Error'", "@Level isn't a column of the rows stats gives; name one of @Service, count(*)")]
    [InlineData("| stats count(*) by @Service | where sum(Bytes) > 1", "sum(Bytes) isn't a column")]
    [InlineData("| stats count(*) by @Service | where 'x'", "A string on its own searches event messages")]
    [InlineData("| stats count(*) | lookup owners on service = @Service", "lookup gives events fields from a lookup table, so it goes before stats")]
    [InlineData("| where count(*) > 1", "count() is an aggregate: it goes in a stats stage")]
    [InlineData("| eval x = a > 1", "eval gives a value, not a condition")]
    [InlineData("| eval x = true", "eval gives a number or text (or a property); this is a boolean")]
    [InlineData("| eval x = if a > 1 then b else c", "Can't tell whether this if gives a number")]
    [InlineData("| eval x.y = 1", "Expected a name (one word, or quoted with backticks)")]
    [InlineData("| eval x 1", "Expected = after x")]
    [InlineData("| parse @Message 'a(b)(c)' as x", "The regular expression has 2 capturing groups; name each, in order")]
    [InlineData("| parse @Message 'abc' as x, y", "The regular expression has no capturing group")]
    [InlineData("| parse @Message as x", "Expected the regular expression, a string")]
    [InlineData("| parse Bytes + 1 'a' as x", "parse works on text")]
    [InlineData("| parse @Message '(a*)+' as x", "A capturing group that can match empty text can't be repeated")]
    [InlineData("| lookup nope on service = @Service", "There's no lookup table named nope")]
    [InlineData("| lookup owners on nope = @Service", "Lookup table owners has no column nope; its columns are service, team, tier")]
    [InlineData("| lookup owners on service = 'api'", "lookup looks up a value of each event")]
    [InlineData("| lookup owners service = @Service", "Expected on and the table's key column")]
    [InlineData("| lookup owners on service = @Timestamp", "lookup looks up a number, text or an attribute, such as lookup owners on service = @Service.")]
    [InlineData("| lookup owners on service = has(Code)", "lookup looks up a value, not a condition")]
    [InlineData("| lookup owners on service = 404", "lookup looks up a value of each event")]
    [InlineData("| lookup owners on service = @Service ci ci", "Expected | and the next stage, or the end of the query")]
    [InlineData("| stats count(*) as n, sum(x) as n", "n is listed twice; name one with as")]
    [InlineData("| stats count(*) by a, time(1m), time(5m)", "Group by one time(...) only")]
    [InlineData("| fields a, a", "a is listed twice")]
    [InlineData("| limit 0", "limit takes a whole number of rows from 1 to 10000")]
    [InlineData("| sort a = 1", "Expected asc, desc, a comma, | and the next stage, or the end of the query")]
    [InlineData("| sort true", "sort takes a value of the rows")]
    [InlineData("a # b | stats count(*)", "Unexpected character '#'")]
    [InlineData("| stats count(*) by a | where a = 1 b", "Expected and/or, | and the next stage, or the end of the query")]
    [InlineData("| parse Items[?].Name '(.*)' as name", "[?] and [*] test the elements of an array in a condition")]
    [InlineData("| parse @Message '(a)(b)(c)(d)(e)(f)(g)(h)(i)' as a, b, c, d, e, f, g, h, i", "parse takes a regular expression of at most 8 capturing groups; this one has 9")]
    [InlineData("| eval t = @Timestamp | stats count(*) by t", "Group by time buckets, such as time(5m), not @Timestamp")]
    [InlineData("| eval k = @Id | eval k2 = k | stats count(*) by k2", "@Id is unique per event, so it can't be grouped by")]
    [InlineData("| eval t = @Timestamp | stats first(t)", "first() takes a property other than @Timestamp and @Id")]
    [InlineData("| eval k = @Id | eval k2 = k | stats last(k2)", "last() takes a property other than @Timestamp and @Id")]
    [InlineData(
        "| stats count(*) by Bytes / 1024, @Service | sort Bytes / 1024",
        "Bytes isn't a column of the rows stats gives; name one of @Service, count(*). To name a key that is an expression, give it a name with as, such as by Bytes / 1024 as name.")]
    [InlineData("| lookup owners on service = lower('api')", "lookup looks up a value of each event")]
    [InlineData("| eval s = 'api' | lookup owners on service = s", "lookup looks up a value of each event")]
    [InlineData("| eval l = @Level | eval l2 = l | where l2 >= 'Loud'", "@Level >= compares severity; use one of 'Verbose'")]
    [InlineData("| eval a = 1 + 1 | eval b = a | where b = 'hello'", "b is a number and 'hello' is text, so they can't be compared")]
    [InlineData("| eval t = @Timestamp | eval t2 = t | where t2 + 1 > 2", "@Timestamp can only be compared with a date/time string or now()")]
    [InlineData("| stats count(*) by @Level as l | where l >= 'Loud'", "l >= compares severity; use one of 'Verbose', 'Debug'")]
    [InlineData("| stats count(*) by @Level as l | eval m = l | where 3 < m", "m > compares severity")]
    [InlineData("a = 1 || b = 2", "|| isn't an operator: join conditions with or. A single | starts a stage of a piped query.")]
    [InlineData("| stats count(*) by time(5m) as t | sort if count(*) > 0 then t else t", "t is a time bucket: sort by it or list it as it is")]
    [InlineData("| stats count(*) by time(5m) as t | where t <= t", "t is a time bucket")]
    [InlineData("| stats count(*) by time(5m) as t | where (if count(*) > 0 then t else null) = null", "t is a time bucket")]
    [InlineData("| stats count(*) by time(5m) | eval x = time(5m) + 1", "time(5m) is a time bucket")]
    [InlineData("| stats count(*) by time(5m) | where time(5m) not in [null]", "time(5m) is a time bucket")]
    [InlineData("| stats count(*) by time(5m) as t | eval u = t | where u in [null]", "u is a time bucket")]
    [InlineData("| stats count(*) by time(5m) as t | where has(t)", "t is a time bucket")]
    [InlineData("| stats count(*) by time(5m) as t | where t contains 'x'", "t is a time bucket: sort by it or list it as it is")]
    [InlineData("| stats count(*) by time(5m) as t | where t in ['2026-12-03T10:00:00Z']", "t is a time bucket")]
    [InlineData("| sort if @Level = 'Error' then A else B", "Can't tell whether this if gives a number, text or a boolean")]
    [InlineData("| stats first(@Level) as l by @Service | where l >= 'Loud'", "l >= compares severity; use one of")]
    [InlineData("| stats count(*) by @Level as l | eval x = if count(*) > 0 then l else 'Error' | where x >= 'Warning'", "@Level >= compares severity; compare it with a level name")]
    [InlineData("| eval x = if @Message = 'a' then @Level else 'Error' | stats count(*) by x | where x > 'Warning'", "@Level > compares severity; compare it with a level name")]
    [InlineData("| stats count(*) by (if @Message = 'a' then @Level else 'Error') as x | where x > 'Warning'", "@Level > compares severity; compare it with a level name")]
    [InlineData("| eval x = if @Message = 'a' then @Level else 'Error' | stats first(x) as l | where 'Warning' < l", "@Level < compares severity; compare it with a level name")]
    [InlineData("| where a = 1 || b = 2", "|| isn't an operator: join conditions with or.")]
    public void Rejects_what_isnt_a_pipeline(string tql, string message)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(tql, lookups: Owners()));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@Level = 'Error' | stats count(*)", TqlTarget.Events, "Piped queries return a table, not events; run them as a query, not a filter.")]
    [InlineData("| stats count(*)", TqlTarget.Spans, "Piped queries return a table, not spans")]
    [InlineData("a = 1 || b = 2", TqlTarget.Events, "|| isn't an operator: join conditions with or.")]
    public void Filters_reject_pipelines(string tql, TqlTarget target, string message) =>
        Assert.Contains(message, Assert.Throws<TqlException>(() => TqlParser.Parse(tql, target)).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("a = 'x|y'", false)]
    [InlineData("`a|b` = 1", false)]
    [InlineData("a = 1 | stats count(*)", true)]
    [InlineData("|", true)]
    [InlineData("a = 'unterminated | stats count(*)", false)]
    [InlineData("a = 'it''s' | stats count(*)", true)]
    [InlineData("a = 'it''s | x'", false)]
    [InlineData("`a``|` = \"b|\"\"c\"", false)]
    [InlineData("a # b | stats count(*)", true)]
    [InlineData("a = \"x\" |", true)]
    public void Pipelines_have_a_bar_outside_quotes(string tql, bool piped) => Assert.Equal(piped, TqlParser.IsPipeline(tql));

    [Fact]
    public void Lookup_references_name_the_tables_of_lookup_stages()
    {
        Assert.Equal(
            ["owners", "geo-ip", "t3"],
            TqlParser.LookupReferences("lookup = 1 | lookup owners on a = b | eval lookup = 1 | lookup `geo-ip` on a = b | LOOKUP 't3' on a = b | where lookup = 'x'"));
        Assert.Empty(TqlParser.LookupReferences("| `lookup` x on a = b"));

        // A query too long to parse names no table, so none is read for it (and a huge one isn't scanned).
        var longest = "| lookup owners on a = b" + new string(' ', TqlParser.MaxLength - 24);
        Assert.Equal(["owners"], TqlParser.LookupReferences(longest));
        Assert.Empty(TqlParser.LookupReferences(longest + " "));
    }

    [Fact]
    public void A_lookup_binds_each_key_once_skipping_empty_keys_with_empty_cells_null()
    {
        var stage = TqlParser.ParseAggregate("| lookup owners on service = @Service", lookups: Owners()).Pipeline!.Lookups.Single();
        var rows = stage.Rows!;
        Assert.Equal(["team", "tier"], rows.Columns);
        Assert.Equal(3, rows.Count);
        Assert.Equal(["""[["api","core","1"],["web",null,"2"],["db",null,null]]"""], rows.Chunks);
        Assert.Equal(["team", "tier"], stage.Fields.Select(f => f.Name));
    }

    [Fact]
    public void A_lookup_splits_its_rows_into_chunks_and_counts_them_as_sent()
    {
        var table = Enumerable.Range(0, 2000).Select(i => (IReadOnlyList<string>)[$"key{i}", new string('x', 20)]).ToList();
        var lookups = new QueryLookups().Add("big", ["k", "v"], table);
        var query = TqlParser.ParseAggregate("| lookup big on k = @Service", lookups: lookups);
        var rows = query.Pipeline!.Lookups.Single().Rows!;
        Assert.True(rows.Chunks.Count > 1);
        Assert.All(rows.Chunks, c => Assert.True(ClickHouseDialect.UrlLength([new SqlParameter("", c)]) <= QueryLookups.MaxChunkLength + 100));
        Assert.Equal(2000, rows.Chunks.Sum(c => System.Text.Json.JsonDocument.Parse(c).RootElement.GetArrayLength()));

        // Each chunk is a parameter of its own; the walk's bound counts them all.
        var statement = SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1");
        Assert.True(ClickHouseDialect.UrlLengthBound(query) >= ClickHouseDialect.UrlLength(statement.Parameters));
    }

    [Fact]
    public void Lookups_are_capped_in_rows_size_and_number()
    {
        var tooMany = new QueryLookups().AddTooLarge("huge", ["k", "v"], QueryLookups.MaxRows + 1);
        Assert.Contains(
            "Lookup table huge has 10,001 rows; a query can look up a table of at most 10,000.",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup huge on k = @Service", lookups: tooMany)).Message,
            StringComparison.Ordinal);

        // Its rows read (as the table grew): more than a query looks up.
        var grown = new QueryLookups().Add("grown", ["k", "v"], Enumerable.Range(0, QueryLookups.MaxRows + 1).Select(i => (IReadOnlyList<string>)[$"k{i}", "v"]).ToList());
        Assert.Contains(
            "Lookup table grown has more than 10,000 rows; a query can look up a table of at most 10,000.",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup grown on k = @Service", lookups: grown)).Message,
            StringComparison.Ordinal);

        var wide = Enumerable.Range(0, 5000).Select(i => (IReadOnlyList<string>)[$"key{i}", new string('x', 60)]).ToList();
        var large = new QueryLookups().Add("wide", ["k", "v"], wide);
        Assert.Contains(
            "The lookup tables of this query are too large to send with it",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup wide on k = @Service", lookups: large)).Message,
            StringComparison.Ordinal);

        var row = new QueryLookups().Add("long", ["k", "v"], [["a", "short"], ["b", new string('x', QueryLookups.MaxChunkLength)]]);
        Assert.Contains(
            "The row of b in lookup table long is too large to look up (over 32 KB as sent).",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup long on k = @Service", lookups: row)).Message,
            StringComparison.Ordinal);

        var heavy = new QueryLookups().AddTooLarge("heavy", ["k", "v"], 5, 2 * 1024 * 1024);
        Assert.Contains(
            "Lookup table heavy is too large for a query to look up: 2,048 KB, at most 1,024 KB.",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup heavy on k = @Service", lookups: heavy)).Message,
            StringComparison.Ordinal);

        // Also when checked before any rows are read (Opus r4), and a long key is quoted short, whole characters only.
        var checking = QueryLookups.ForChecking(complete: true).AddColumns("owners", ["service", "team"]).AddTooLarge("heavy", ["k", "v"], 5, 2 * 1024 * 1024);
        Assert.Contains(
            "Lookup table heavy is too large",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup owners on service = @Service | lookup heavy on k = @Service", lookups: checking)).Message,
            StringComparison.Ordinal);
        var key = new string('k', 63) + "😀" + new string('k', 40);
        var longKey = new QueryLookups().Add("long", ["k", "v"], [[key, new string('x', 40_000)]]);
        Assert.Contains(
            $"The row of {new string('k', 63)}... in lookup table long",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup long on k = @Service", lookups: longKey)).Message,
            StringComparison.Ordinal);

        var five = string.Concat(Enumerable.Repeat(" | lookup owners on service = @Service", 5));
        Assert.Contains("Too many lookup stages (over 4)", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(five, lookups: Owners())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_its_tables_a_lookup_is_checked_but_cant_run()
    {
        var query = TqlParser.ParseAggregate("| lookup anything on key = @Service | stats count(*) by team");
        Assert.Null(query.Pipeline!.Lookups.Single().Rows);
        Assert.Throws<InvalidOperationException>(() => SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1"));

        // Its columns unknown, any field defined before it may be one of them: read as an attribute after it. A field of a
        // built-in stays one.
        const string Shadowed = "| eval team = 1, t = @Timestamp | lookup owners on service = @Service | where team = 'core' and t > now() - 1h";
        foreach (var lookups in (QueryLookups?[])[null, QueryLookups.ForChecking()])
        {
            var checkedOnly = TqlParser.ParseAggregate(Shadowed, lookups: lookups);
            var where = (AndPredicate)checkedOnly.Pipeline!.EventConditions.Single();
            Assert.IsType<AttributeProperty>(((Comparison)where.Left).Property);
        }

        Assert.Contains(
            "team is a number and 'core' is text",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Shadowed, lookups: QueryLookups.ForChecking().AddColumns("owners", ["service", "tier"]))).Message,
            StringComparison.Ordinal);
        TqlParser.ParseAggregate(Shadowed, lookups: QueryLookups.ForChecking().AddColumns("owners", ["service", "team"]));

        // Sol r3: a field of a built-in the table may give a column of its name (text) passes either way it turns out; what
        // fails both ways (or before the lookup) is still the error, the first way's.
        const string Retyped = "| eval team = @Timestamp | lookup owners on service = @Service | where team = 'green'";
        foreach (var lookups in (QueryLookups?[])[null, QueryLookups.ForChecking()])
        {
            TqlParser.ParseAggregate(Retyped, lookups: lookups);
            Assert.Contains(
                "Compare @Timestamp with a date/time string",
                Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Retyped + " and team > now() - 1h", lookups: lookups)).Message,
                StringComparison.Ordinal);
            Assert.Contains(
                "Unexpected",
                Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| eval team = @Timestamp | lookup owners on service = @Service | where team = )", lookups: lookups)).Message,
                StringComparison.Ordinal);
        }

        Assert.Contains(
            "Compare @Timestamp with a date/time string",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Retyped, lookups: QueryLookups.ForChecking().AddColumns("owners", ["service", "tier"]))).Message,
            StringComparison.Ordinal);
    }

    // Sol r2: a query is checked before it runs with every table there is, so a table that isn't there is the error before
    // another's rows are read.
    [Fact]
    public void Checked_with_every_table_there_is_a_lookup_of_another_is_an_error()
    {
        var every = QueryLookups.ForChecking(complete: true).AddColumns("owners", ["service", "team"]);
        TqlParser.ParseAggregate("| lookup owners on service = @Service", lookups: every);
        Assert.Contains(
            "There's no lookup table named other",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup owners on service = @Service | lookup other on k = @Service", lookups: every)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Checked_with_its_tables_columns_a_lookup_types_its_fields_as_they_run()
    {
        // team and tier are text, as they run (unknown attributes, without the table, have no type for if to give).
        const string Text = "| lookup owners on service = @Service | eval label = if @Service = 'api' then team else tier";
        var checking = QueryLookups.ForChecking().AddColumns("owners", ["service", "team", "tier"]);
        var query = TqlParser.ParseAggregate(Text, lookups: checking);
        var label = query.Columns[^1];
        Assert.Equal(("label", ColumnType.String, ColumnKind.Group), (label.Name, label.Type, label.Kind));
        Assert.Null(query.Pipeline!.Lookups.Single().Rows);
        Assert.Throws<InvalidOperationException>(() => SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1"));
        Assert.Contains("Can't tell whether this if gives", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Text)).Message, StringComparison.Ordinal);

        // A table it doesn't know is checked as without tables; a column the table lacks is an error.
        TqlParser.ParseAggregate("| lookup other on k = @Service | stats count(*) by v", lookups: checking);
        Assert.Contains(
            "Lookup table owners has no column nope; its columns are service, team, tier",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup owners on nope = @Service", lookups: checking)).Message,
            StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => new QueryLookups().AddColumns("owners", ["service"]));
    }

    [Fact]
    public void Fields_of_fields_are_measured_without_walking_them_again()
    {
        // Each field doubles the one before: written out, 2^60 terms. Refused at once, not after a walk of them.
        var doubling = "| eval f0 = a" + string.Concat(Enumerable.Range(1, 60).Select(i => $" | eval f{i} = f{i - 1} + f{i - 1}"));
        var clock = Stopwatch.StartNew();
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(doubling));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
        Assert.Contains("is too large as it runs", error.Message, StringComparison.Ordinal);

        // A chain nested past the depth limit.
        var deep = "| eval f = a" + string.Concat(Enumerable.Repeat(" | eval f = f + 1", 70));
        Assert.Contains("nested too deeply", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(deep)).Message, StringComparison.Ordinal);

        // Also through a condition that matches, lists or has a field (Neon r3: ClickHouse refused 110 levels).
        foreach (var condition in (string[])["a search 'x'", "a like 'x'", "a in ['x', 'y']", "has(a)", "a = 'x'"])
        {
            string Chain(int levels) => "| eval a = 'x', " + string.Join(", ", Enumerable.Repeat($"a = if {condition} then 'x' else 'y'", levels)) + " | fields a";
            TqlParser.ParseAggregate(Chain(TqlParser.MaxDepth));
            Assert.Contains("nested too deeply", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Chain(TqlParser.MaxDepth + 1))).Message, StringComparison.Ordinal);
        }

        // A not, or an and inside an or, nests too (Sol r4: 59 fields of seven nots each passed ClickHouse's AST depth);
        // a run of one of them, written flat, is one level however long.
        foreach (var (condition, levels) in ((string, int)[])[("not not not not not not not a = 'x'", 8), ("b = 1 or (c = 1 and (d = 1 or a = 'x'))", 4)])
        {
            string Chain(int count) => "| eval a = 'x', " + string.Join(", ", Enumerable.Repeat($"a = if {condition} then 'x' else 'y'", count)) + " | fields a";
            TqlParser.ParseAggregate(Chain(TqlParser.MaxDepth / levels));
            Assert.Contains("nested too deeply", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Chain((TqlParser.MaxDepth / levels) + 1))).Message, StringComparison.Ordinal);
        }

        var flat = "| eval a = 'x', " + string.Join(", ", Enumerable.Repeat("a = if a = 'x' and b = 1 and c = 1 and d = 1 and e = 1 and f = 1 then 'x' else 'y'", TqlParser.MaxDepth / 2)) + " | fields a";
        TqlParser.ParseAggregate(flat);

        // Uses of a field add up across the query.
        var big = "| eval f = " + string.Join(" + ", Enumerable.Range(0, 40).Select(i => $"a{i}")) + " | where " + string.Join(" or ", Enumerable.Range(0, 140).Select(_ => "f > 1"));
        Assert.Contains("This piped query is too large as it runs", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(big)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sizes_count_each_field_at_each_use()
    {
        var query = TqlParser.ParseAggregate("| eval f = a + b | where f > 1 and f < 2");
        var once = TqlParser.ParseAggregate("| where a + b > 1 and a + b < 2");
        Assert.True(query.Size() > once.Size());
        Assert.Equal(TqlTree.Size(query, recorded: true), query.Size());
    }

    [Fact]
    public void Attribute_reads_count_each_field_at_each_use()
    {
        // Each use of f reads a, b, c and d again: small as written, but 130 uses read attributes 520 times and more.
        static string Uses(int n) => "| eval f = a + b + c + d | where " + string.Join(" or ", Enumerable.Range(0, n).Select(_ => "f > 1"));
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Uses(130)));
        Assert.Contains("This piped query reads attributes too many times as it runs: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(", at most 512 (a field reads what its definition reads each time it is used)", error.Message, StringComparison.Ordinal);
        TqlParser.ParseAggregate(Uses(120));
    }

    [Fact]
    public void Columns_are_counted_after_the_stages_that_choose_them()
    {
        IReadOnlyList<string> columns = ["k", .. Enumerable.Range(0, 70).Select(i => $"c{i}")];
        IReadOnlyList<string> row = ["api", .. Enumerable.Range(0, 70).Select(i => $"v{i}")];
        var wide = new QueryLookups().Add("wide", columns, [row]);
        Assert.Contains(
            "This piped query gives too many columns (73, at most 64); choose some with fields, such as | fields @Timestamp, team.",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup wide on k = @Service", lookups: wide)).Message,
            StringComparison.Ordinal);
        Assert.Equal(["c0", "c69"], TqlParser.ParseAggregate("| lookup wide on k = @Service | fields c0, c69", lookups: wide).Columns.Select(c => c.Name));
        Assert.Equal(["c5", "count(*)"], TqlParser.ParseAggregate("| lookup wide on k = @Service | stats count(*) by c5", lookups: wide).Columns.Select(c => c.Name));
    }

    [Fact]
    public void A_column_of_the_level_orders_by_severity()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) by @Level as l | where l >= 'warning' and 'Error' > l");
        foreach (var dialect in (ISqlDialect[])[DuckDbDialect.Instance, ClickHouseDialect.Instance])
        {
            var statement = SqlTranslator.TranslateAggregate(query, dialect, "events", [], "1");
            Assert.Contains("coalesce(CASE tql_c0 WHEN 'Verbose' THEN 0 WHEN 'Debug' THEN 1", statement.Sql, StringComparison.Ordinal);
            Assert.Equal([3.0, 4.0], statement.Parameters.Select(p => Convert.ToDouble(p.Value, System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    [Fact]
    public void The_length_of_a_column_of_json_is_its_texts_or_its_arrays()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) by Tags | where length(Tags) > 1");
        Assert.Contains("json_array_length(tql_c0, '$')", SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql, StringComparison.Ordinal);
        Assert.Contains("JSONLength(", SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pipeline_whose_stages_are_all_left_out_prints_one_that_gives_its_columns()
    {
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = null });
        var query = TqlParser.ParseAggregate("@Level = 'Error' | where @Service = {{v}}", variables: variables);
        Assert.Empty(query.Pipeline!.Stages);
        var printed = query.ToQueryText();
        Assert.Equal("(@Level = 'Error') | fields @Timestamp, @Level, @Message", printed);
        Assert.Equal(query.Columns.Select(c => c.Name), TqlParser.ParseAggregate(printed).Columns.Select(c => c.Name));
    }

    [Theory]
    [InlineData(1, "=")]
    [InlineData(2, "=")]
    [InlineData(2, ">")]
    [InlineData(2, "like")]
    public void A_time_bucket_compared_with_a_variable_is_a_time_bucket_however_many_values(int count, string op)
    {
        var values = Enumerable.Range(1, count).Select(d => $"2026-01-0{d}T00:00:00Z").ToList();
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = values });

        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate($"| stats count(*) by time(5m) as t | where t {op} {{{{v}}}}", variables: variables));

        Assert.StartsWith("t is a time bucket: sort by it or list it as it is", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_table_looked_up_again_by_the_same_column_counts_once()
    {
        // One table's rows take most of what a query can send: twice is too much, unless it is the same rows again.
        var rows = Enumerable.Range(0, 1500).Select(i => (IReadOnlyList<string>)[$"key{i}", new string('x', 100)]).ToList();
        var lookups = new QueryLookups().Add("t", ["k", "v"], rows).Add("t2", ["k", "v"], rows);
        var twice = TqlParser.ParseAggregate("| lookup t on k = @Service | lookup t on k = @Message", lookups: lookups);
        var stages = twice.Pipeline!.Lookups.ToList();
        Assert.Same(stages[0].Rows, stages[1].Rows);
        Assert.Contains(
            "too large to send with it (over 256 KB as sent, URL-encoded",
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| lookup t on k = @Service | lookup t2 on k = @Message", lookups: lookups)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Columns_of_the_level_and_of_attributes_after_stats()
    {
        // first() and last() of @Level order by severity; typeof() reads a column of an attribute's value.
        var query = TqlParser.ParseAggregate("| stats first(@Level) as l, last(Tags) as t by @Service | where l >= 'warning' and typeof(t) = 'array'");
        var duck = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql;
        Assert.Contains("coalesce(CASE tql_c1 WHEN 'Verbose' THEN 0", duck, StringComparison.Ordinal);
        Assert.Contains("CASE json_type(tql_c2, '$') WHEN 'VARCHAR' THEN 'string'", duck, StringComparison.Ordinal);
        Assert.Contains("JSONType(tql_c2) = 'Array', 'array'", SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Sql, StringComparison.Ordinal);

        // A column that may hold a level (of an if that can give it) compares with = as text, as before stats.
        TqlParser.ParseAggregate("| eval x = if @Message = 'a' then @Level else 'Error' | stats count(*) by x | where x = 'Error'");

        // count(distinct) counts a field called distinct.
        var distinct = TqlParser.ParseAggregate("| eval distinct = @Service | stats count(distinct)");
        Assert.IsType<ComputedProperty>(distinct.Aggregates.Single().Argument);
    }

    [Fact]
    public void Translates_a_stats_pipeline_on_duckdb()
    {
        var query = TqlParser.ParseAggregate(
            "@Level = 'Error' | parse @Message 'user=(\\w+) took (\\d+)ms' as user, ms | stats count(*) as n, max(to_number(ms)) by user | where n > 1 | sort n desc | limit 3");
        var statement = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", ["timestamp >= $from"], "$limit");
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_c2 AS tql_o2 FROM (SELECT CASE WHEN regexp_matches(message, $tql1) THEN regexp_extract(message, $tql1, 2) END AS tql_c0, "
            + "count(*) AS tql_c1, max(list_transform([CASE WHEN regexp_matches(message, $tql1) THEN regexp_extract(message, $tql1, 3) END], "
            + "lambda tql_l2: list_filter([CASE WHEN regexp_full_match(tql_l2, '-?[0-9]+([.][0-9]+)?([eE][+-]?[0-9]+)?') THEN TRY_CAST(tql_l2 AS DOUBLE) END], lambda v: isfinite(v))[1])[1]) AS tql_c2 "
            + "FROM events WHERE timestamp >= $from AND (level = $tql0) GROUP BY tql_c0) AS tql_s "
            + "WHERE coalesce(list_filter([CAST(tql_c1 AS DOUBLE)], lambda v: isfinite(v))[1] > CAST($tql2 AS DOUBLE), false) "
            + "ORDER BY list_filter([CAST(tql_c1 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, list_filter([CAST(tql_c1 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, "
            + "tql_c0 ASC NULLS LAST LIMIT $limit",
            statement.Sql);
        Assert.Equal(["Error", "(user=(\\w+) took (\\d+)ms)", 1.0], statement.Parameters.Select(p => p.Value));
        Assert.Equal(3, query.Limit);
    }

    [Fact]
    public void Translates_a_stats_pipeline_on_clickhouse()
    {
        var query = TqlParser.ParseAggregate(
            "@Level = 'Error' | parse @Message 'user=(\\w+) took (\\d+)ms' as user, ms | stats count(*) as n, max(to_number(ms)) by user | where n > 1 | sort n desc | limit 3");
        var statement = SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", ["timestamp >= {from:DateTime64(9)}"], "{limit:UInt32}");
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_c2 AS tql_o2 FROM (SELECT if(match(message, {tql1:String}), extract(message, {tql1:String}), NULL) AS tql_c0, "
            + "count(*) AS tql_c1, max(arrayMap(tql_l2 -> arrayFilter(v -> isFinite(v), [toNullable(if(match(tql_l2, '^-?[0-9]+([.][0-9]+)?([eE][+-]?[0-9]+)?$'), toFloat64OrNull(tql_l2), NULL))])[1], "
            + "[if(match(message, {tql1:String}), regexpExtract(message, {tql1:String}, 2), NULL)])[1]) AS tql_c2 "
            + "FROM events WHERE timestamp >= {from:DateTime64(9)} AND (level = {tql0:String}) GROUP BY tql_c0) AS tql_s "
            + "WHERE coalesce(arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] > toFloat64({tql2:String}), false) "
            + "ORDER BY arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] DESC NULLS LAST, arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] DESC NULLS LAST, "
            + "tql_c0 ASC NULLS LAST LIMIT {limit:UInt32}",
            statement.Sql);
        Assert.Equal(["Error", "(?-s)\\b\\B|(?:user=(\\w+) took (\\d+)ms)", "1"], statement.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Translates_a_pipeline_of_events_newest_first()
    {
        var query = TqlParser.ParseAggregate("| eval svc = lower(@Service) | where svc = 'api' | fields @Timestamp, svc, @Id | sort @Timestamp | limit 2");
        Assert.Equal(
            "SELECT timestamp AS tql_o0, lower(service) AS tql_o1, CAST(id AS VARCHAR) AS tql_o2 FROM events WHERE timestamp >= $from AND coalesce(lower(service) = $tql0, false) "
            + "ORDER BY timestamp ASC NULLS LAST, timestamp DESC, id DESC LIMIT $limit",
            SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", ["timestamp >= $from"], "$limit").Sql);
        Assert.Equal(
            "SELECT timestamp AS tql_o0, lowerUTF8(replaceAll(replaceAll(service, 'İ', 'I'), 'Σ', 'σ')) AS tql_o1, toString(id) AS tql_o2 FROM events "
            + "WHERE coalesce(lowerUTF8(replaceAll(replaceAll(service, 'İ', 'I'), 'Σ', 'σ')) = {tql0:String}, false) "
            + "ORDER BY timestamp ASC NULLS LAST, timestamp DESC, toString(id) DESC LIMIT 2",
            SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "2").Sql);
    }

    // Unsorted, rows tied on a first aggregate of an attribute's JSON are in a select's order: by its number, then its text
    // (Opus r6), not by the exact integer sort uses.
    [Fact]
    public void Unsorted_stats_rows_order_a_json_first_aggregate_as_a_select_does()
    {
        string Sql(string query) => SqlTranslator.TranslateAggregate(TqlParser.ParseAggregate(query), DuckDbDialect.Instance, "events", [], "$limit").Sql;

        Assert.EndsWith("ORDER BY TRY_CAST(tql_c1 AS DOUBLE) DESC NULLS LAST, tql_c1 DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT $limit", Sql("| stats first(Code) by @Service"), StringComparison.Ordinal);
        Assert.Contains("ORDER BY TRY_CAST(a0 AS DOUBLE) DESC NULLS LAST, a0 DESC NULLS LAST, g0 ASC NULLS LAST", Sql("select first(Code) group by @Service"), StringComparison.Ordinal);
    }

    [Fact]
    public void Translates_a_lookup_as_a_join_on_its_bound_rows()
    {
        var query = TqlParser.ParseAggregate("| lookup owners on service = @Service | stats count(*) by team, time(1h) | eval share = count(*) / 10", lookups: Owners());
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_c2 AS tql_o2, (list_filter([(list_filter([CAST(tql_c2 AS DOUBLE)], lambda v: isfinite(v))[1] / CAST($tql2 AS DOUBLE))], lambda v: isfinite(v))[1] + 0) AS tql_o3 "
            + "FROM (SELECT tql_j0_0 AS tql_c0, time_bucket(to_milliseconds($tql1), timestamp, TIMESTAMPTZ '1970-01-01 00:00:00+00') AS tql_c1, count(*) AS tql_c2 "
            + "FROM events LEFT JOIN (SELECT tql_j0_r[1] AS tql_j0_k, tql_j0_r[2] AS tql_j0_0, tql_j0_r[3] AS tql_j0_1 FROM (SELECT unnest(flatten([from_json($tql0, '[[\"VARCHAR\"]]')])) AS tql_j0_r) AS tql_j0_u) AS tql_j0 "
            + "ON tql_j0.tql_j0_k = service GROUP BY tql_c0, tql_c1) AS tql_s "
            + "ORDER BY tql_c1 ASC, list_filter([CAST(tql_c2 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT 1",
            SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql);
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_c2 AS tql_o2, (arrayFilter(v -> isFinite(v), [toNullable((arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c2))])[1] / toFloat64({tql2:String})))])[1] + 0) AS tql_o3 "
            + "FROM (SELECT tql_j0_0 AS tql_c0, toStartOfInterval(timestamp, toIntervalMillisecond({tql1:Int64})) AS tql_c1, count(*) AS tql_c2 "
            + "FROM events LEFT JOIN (SELECT tql_j0_r[1] AS tql_j0_k, tql_j0_r[2] AS tql_j0_0, tql_j0_r[3] AS tql_j0_1 FROM (SELECT arrayJoin(arrayConcat(JSONExtract({tql0:String}, 'Array(Array(Nullable(String)))'))) AS tql_j0_r)) AS tql_j0 "
            + "ON tql_j0.tql_j0_k = if(timestamp = timestamp, service, NULL) GROUP BY tql_c0, tql_c1) AS tql_s "
            + "ORDER BY tql_c1 ASC, arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c2))])[1] DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT 1",
            SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Sql);
    }

    [Fact]
    public void Translates_a_lookup_ignoring_case_as_a_join_on_lowered_keys_first_row_first()
    {
        var query = TqlParser.ParseAggregate("| lookup owners on service = @Service ci | fields team", lookups: Owners());
        Assert.Equal(
            "SELECT tql_j0_0 AS tql_o0 FROM events LEFT JOIN (SELECT lower(tql_j0_r[1]) AS tql_j0_k, tql_j0_r[2] AS tql_j0_0, tql_j0_r[3] AS tql_j0_1 FROM "
            + "(SELECT arg_min(tql_j0_r, tql_j0_i) AS tql_j0_r FROM (SELECT unnest(tql_j0_l) AS tql_j0_r, generate_subscripts(tql_j0_l, 1) AS tql_j0_i "
            + "FROM (SELECT flatten([from_json($tql0, '[[\"VARCHAR\"]]')]) AS tql_j0_l)) GROUP BY lower(tql_j0_r[1])) AS tql_j0_u) AS tql_j0 "
            + "ON tql_j0.tql_j0_k = lower(service) ORDER BY timestamp DESC, id DESC LIMIT 1",
            SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql);
        Assert.Equal(
            "SELECT tql_j0_0 AS tql_o0 FROM events LEFT JOIN (SELECT lowerUTF8(replaceAll(replaceAll(tql_j0_r[1], 'İ', 'I'), 'Σ', 'σ')) AS tql_j0_k, tql_j0_r[2] AS tql_j0_0, tql_j0_r[3] AS tql_j0_1 FROM "
            + "(SELECT argMin(tql_j0_e, tql_j0_i) AS tql_j0_r FROM (SELECT arrayConcat(JSONExtract({tql0:String}, 'Array(Array(Nullable(String)))')) AS tql_j0_l) "
            + "ARRAY JOIN tql_j0_l AS tql_j0_e, arrayEnumerate(tql_j0_l) AS tql_j0_i GROUP BY lowerUTF8(replaceAll(replaceAll(tql_j0_e[1], 'İ', 'I'), 'Σ', 'σ')))) AS tql_j0 "
            + "ON tql_j0.tql_j0_k = if(timestamp = timestamp, lowerUTF8(replaceAll(replaceAll(service, 'İ', 'I'), 'Σ', 'σ')), NULL) ORDER BY timestamp DESC, toString(id) DESC LIMIT 1",
            SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Sql);
    }

    [Fact]
    public void A_lookup_by_a_number_joins_on_its_text()
    {
        var query = TqlParser.ParseAggregate("| lookup owners on service = Code | fields team", lookups: Owners());
        var sql = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql;
        Assert.Contains("ON tql_j0.tql_j0_k = coalesce(CASE WHEN json_type(attributes, $tql1) = 'VARCHAR'", sql, StringComparison.Ordinal);
        Assert.Contains("CAST(CASE WHEN json_type(attributes, $tql1) IN ('BIGINT', 'UBIGINT')", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void A_column_of_json_compares_and_tests_null_as_a_value()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) by Http.Status as status | where status = 500 or status = 'x' or has(status) or status = null");
        var sql = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql;
        Assert.Contains("CASE WHEN json_type(tql_c0, '$') IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CAST(json_extract_string(tql_c0, '$') AS DOUBLE) END", sql, StringComparison.Ordinal);
        Assert.Contains("CASE WHEN json_type(tql_c0, '$') = 'VARCHAR' THEN json_extract_string(tql_c0, '$') END", sql, StringComparison.Ordinal);
        Assert.Contains("(NOT (tql_c0 IS NULL))", sql, StringComparison.Ordinal);
        Assert.Contains("(tql_c0 IS NULL)", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void A_column_of_json_compares_with_a_large_integer_exactly()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) by Big | where Big = 9007199254740993 or 9007199254740993 < Big");
        var duck = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1");
        Assert.Contains(
            "coalesce(CASE WHEN regexp_full_match(tql_c0, '-?[0-9]{1,20}') AND TRY_CAST(tql_c0 AS HUGEINT) BETWEEN CAST('-9223372036854775808' AS HUGEINT) "
            + "AND CAST('18446744073709551615' AS HUGEINT) THEN TRY_CAST(tql_c0 AS HUGEINT) END = CAST($tql1 AS HUGEINT), ",
            duck.Sql,
            StringComparison.Ordinal);
        Assert.Contains("TRY_CAST(tql_c0 AS HUGEINT) END > CAST($tql1 AS HUGEINT), ", duck.Sql, StringComparison.Ordinal); // flipped
        Assert.Equal("9007199254740993", duck.Parameters.Single(p => p.Name == "tql1").Value);

        var clickHouse = SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Sql;
        Assert.Contains(
            "coalesce(if(match(tql_c0, '^-?[0-9]{1,20}$') AND toInt128OrNull(tql_c0) BETWEEN toInt128('-9223372036854775808') AND toInt128('18446744073709551615'), "
            + "toInt128OrNull(tql_c0), NULL) = toInt128({tql1:String}), ",
            clickHouse,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_number_column_that_isnt_finite_is_null()
    {
        var query = TqlParser.ParseAggregate("| stats sum(Bytes) as n | where n = null");
        Assert.EndsWith(
            "AS tql_s WHERE (list_filter([CAST(tql_c0 AS DOUBLE)], lambda v: isfinite(v))[1] IS NULL) LIMIT 1",
            SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Fields_of_the_time_and_id_are_those_properties()
    {
        // A field of a field of the time compares as the time does.
        var query = TqlParser.ParseAggregate("| eval t = @Timestamp | eval t2 = t | where t2 > now() - 1h");
        Assert.IsType<NowLiteral>(((Comparison)query.Pipeline!.EventConditions.Single()).Value);
    }

    [Fact]
    public void Parse_fields_extract_their_own_group()
    {
        var query = TqlParser.ParseAggregate("| parse @Message 'a(b)(c)?(d)' as x, y, z");
        var extracts = query.Pipeline!.Stages.OfType<ParseStage>().Single().Fields.Select(f => (FunctionCall)f.Value).ToList();
        Assert.Equal([2, 3, 3], extracts.Select(f => f.Arguments.Count));
        Assert.Equal(2.0, ((NumberLiteral)extracts[1].Arguments[2]).Value);
        Assert.Equal(3.0, ((NumberLiteral)extracts[2].Arguments[2]).Value);

        var matcher = TqlRegex.CompileExtract("a(b)(c)?(d)");
        Assert.Equal("b", matcher.Extract("xabdx"));
        Assert.Equal("", matcher.Extract("xabdx", 2));
        Assert.Equal("d", matcher.Extract("xabdx", 3));
        Assert.Equal("c", matcher.Extract("abcd", 2));
    }

    [Fact]
    public void Shadowed_attributes_and_fields_of_one_key()
    {
        var query = TqlParser.ParseAggregate("| eval a = b + 1 | where a > 1 and a.c = 2");
        var where = (AndPredicate)query.Pipeline!.EventConditions.Single();
        Assert.IsType<ComputedProperty>(((ValueComparison)where.Left).Left);
        Assert.IsType<AttributeProperty>(((Comparison)where.Right).Property); // a.c is still the attribute

        // A field named as a keyword is named as the attribute of its name would be.
        var keyword = TqlParser.ParseAggregate("| eval `if` = 1, `and` = 2 | where `if` = 1 and `and` = 2");
        var both = (AndPredicate)keyword.Pipeline!.EventConditions.Single();
        Assert.IsType<ComputedProperty>(((ValueComparison)both.Left).Left);
        Assert.IsType<ComputedProperty>(((ValueComparison)both.Right).Left);
    }

    [Fact]
    public void Later_stats_number_their_columns_on_and_keep_what_their_keys_hold()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) as n by time(1h) as t, @Level as l | stats max(n) as peak by t, l | stats sum(peak) by time(1d), l");
        var stages = query.Pipeline!.StatsStages;

        // Each stats' columns are numbered on from the last's; the first stats' aggregates and keys are the query's.
        Assert.Equal([0, 3, 6], stages.Select(s => s.Index));
        Assert.Equal(["count(*)"], query.Aggregates.Select(a => a.ToString()));
        Assert.Equal(["time(1h)", "@Level"], query.GroupBy.Select(k => k.ToString()));
        Assert.Equal(3, ((TimeBucket)stages[2].Keys[0]).Column!.Index);
        Assert.Null(((TimeBucket)stages[0].Keys[0]).Column);

        // The last stats decides the columns; a time key says its buckets' width, a key of the level stays one.
        Assert.Equal(["time(1d):time:group:", "l:string:group:", "sum(peak):number:aggregate:"], query.Columns.Select(Describe));
        var middle = TqlParser.ParseAggregate("| stats count(*) as n by time(1h) as t, @Level as l | stats max(n) as peak by t, l | where l >= 'Warning'");
        Assert.Equal(["t:time:group:time(1h)", "l:string:group:", "peak:number:aggregate:max(n)"], middle.Columns.Select(Describe));
        Assert.Contains("coalesce(CASE tql_c4 WHEN 'Verbose' THEN 0", SqlTranslator.TranslateAggregate(middle, DuckDbDialect.Instance, "events", [], "1").Sql, StringComparison.Ordinal);

        static string Describe(ResultColumn c) => $"{c.Name}:{c.Type.ToString().ToLowerInvariant()}:{c.Kind.ToString().ToLowerInvariant()}:{c.Of}";
    }

    [Fact]
    public void Sort_and_limit_are_each_parts_own()
    {
        var limited = TqlParser.ParseAggregate("| stats count(*) as n by @Service | sort n desc | limit 3 | limit 4 | stats sum(n) as top | limit 5");
        var parts = limited.Pipeline!.Parts;
        Assert.Equal([3, 5], parts.Select(p => p.Limit));
        Assert.Equal(5, limited.Limit);
        Assert.Empty(limited.Pipeline.Order);
        Assert.Equal(["n desc"], limited.Pipeline.SortsRun.Select(k => k.ToString()));

        // The result's limit is the last part's; a sort without a limit before a later stats isn't run.
        Assert.Null(TqlParser.ParseAggregate("| stats count(*) as n by @Service | limit 3 | stats sum(n)").Limit);
        var unlimited = TqlParser.ParseAggregate("| stats count(*) as n by @Service | sort n | stats sum(n) as s by n | sort s").Pipeline!;
        Assert.Equal(["s"], unlimited.SortsRun.Select(k => k.ToString()));
        Assert.DoesNotContain("tql_s1_r", SqlTranslator.TranslateAggregate(TqlParser.ParseAggregate("| stats count(*) as n by @Service | sort n | stats sum(n)"), DuckDbDialect.Instance, "events", [], "1").Sql, StringComparison.Ordinal);

        // Where filters its own part's rows.
        var filtered = TqlParser.ParseAggregate("| stats count(*) as n by @Service | where n > 1 | stats count(*) as c | where c > 0").Pipeline!;
        Assert.Equal(["(n > 1)", "(c > 0)"], filtered.Parts.Select(p => p.RowConditions.Single().ToString()));
        Assert.Equal("(c > 0)", filtered.RowConditions.Single().ToString());
    }

    [Fact]
    public void Translates_stats_of_stats_on_duckdb()
    {
        var query = TqlParser.ParseAggregate("@Level = 'Error' | stats count(*) as n by @Service, time(1h) | stats count(*) as busy_hours by @Service | where busy_hours > 3");
        var statement = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "$limit");
        Assert.Equal(
            "SELECT tql_c3 AS tql_o0, tql_c4 AS tql_o1 FROM (SELECT tql_c0 AS tql_c3, count(*) AS tql_c4 FROM (SELECT service AS tql_c0, "
            + "time_bucket(to_milliseconds($tql1), timestamp, TIMESTAMPTZ '1970-01-01 00:00:00+00') AS tql_c1, count(*) AS tql_c2 FROM events WHERE (level = $tql0) "
            + "GROUP BY tql_c0, tql_c1) AS tql_s1 GROUP BY tql_c3) AS tql_s WHERE coalesce(list_filter([CAST(tql_c4 AS DOUBLE)], lambda v: isfinite(v))[1] > CAST($tql2 AS DOUBLE), false) "
            + "ORDER BY list_filter([CAST(tql_c4 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, tql_c3 ASC NULLS LAST LIMIT $limit",
            statement.Sql);
        Assert.Equal(["Error", 3_600_000L, 3.0], statement.Parameters.Select(p => p.Value));

        // A limit before a later stats: that part's first rows in its order (its sort, then its default one).
        var top = TqlParser.ParseAggregate("| stats count(*) as n by time(1h) as t, @Service | sort n desc | limit 3 | stats max(n) by time(1d)");
        Assert.Equal(
            "SELECT tql_c3 AS tql_o0, tql_c4 AS tql_o1 FROM (SELECT time_bucket(to_milliseconds($tql2), tql_c0, TIMESTAMPTZ '1970-01-01 00:00:00+00') AS tql_c3, "
            + "max(list_filter([CAST(tql_c2 AS DOUBLE)], lambda v: isfinite(v))[1]) AS tql_c4 FROM (SELECT * FROM (SELECT time_bucket(to_milliseconds($tql0), timestamp, "
            + "TIMESTAMPTZ '1970-01-01 00:00:00+00') AS tql_c0, service AS tql_c1, count(*) AS tql_c2 FROM events GROUP BY tql_c0, tql_c1) AS tql_s1_r "
            + "ORDER BY list_filter([CAST(tql_c2 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, tql_c0 ASC, list_filter([CAST(tql_c2 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, "
            + "tql_c1 ASC NULLS LAST LIMIT $tql1) AS tql_s1 GROUP BY tql_c3) AS tql_s "
            + "ORDER BY tql_c3 ASC, list_filter([CAST(tql_c4 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST LIMIT $limit",
            SqlTranslator.TranslateAggregate(top, DuckDbDialect.Instance, "events", [], "$limit").Sql);
    }

    [Fact]
    public void Translates_stats_of_stats_on_clickhouse()
    {
        var query = TqlParser.ParseAggregate("@Level = 'Error' | stats count(*) as n by @Service, time(1h) | stats count(*) as busy_hours by @Service | where busy_hours > 3");
        var statement = SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "{limit:UInt32}");
        Assert.Equal(
            "SELECT tql_c3 AS tql_o0, tql_c4 AS tql_o1 FROM (SELECT tql_c0 AS tql_c3, count(*) AS tql_c4 FROM (SELECT service AS tql_c0, "
            + "toStartOfInterval(timestamp, toIntervalMillisecond({tql1:Int64})) AS tql_c1, count(*) AS tql_c2 FROM events WHERE (level = {tql0:String}) "
            + "GROUP BY tql_c0, tql_c1) AS tql_s1 GROUP BY tql_c3) AS tql_s WHERE coalesce(arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c4))])[1] > toFloat64({tql2:String}), false) "
            + "ORDER BY arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c4))])[1] DESC NULLS LAST, tql_c3 ASC NULLS LAST LIMIT {limit:UInt32}",
            statement.Sql);

        var top = TqlParser.ParseAggregate("| stats count(*) as n by @Service | sort n desc | limit 3 | stats sum(n) as top3");
        Assert.Equal(
            "SELECT tql_c2 AS tql_o0 FROM (SELECT sum(arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1]) AS tql_c2 FROM (SELECT * FROM "
            + "(SELECT service AS tql_c0, count(*) AS tql_c1 FROM events GROUP BY tql_c0) AS tql_s1_r ORDER BY arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] DESC NULLS LAST, "
            + "arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT {tql0:Int64}) AS tql_s1) AS tql_s LIMIT 1",
            SqlTranslator.TranslateAggregate(top, ClickHouseDialect.Instance, "events", [], "1").Sql);
    }

    [Fact]
    public void A_query_of_more_than_one_stats_isnt_read_from_a_rollup()
    {
        Assert.NotNull(Rollups.RollupMatcher.Selected(TqlParser.ParseAggregate("| stats count(*) by @Service")));
        Assert.Null(Rollups.RollupMatcher.Selected(TqlParser.ParseAggregate("| stats count(*) by @Service | stats count(*)")));
    }

    // Printed to parse again, a run of and prints flat and parses back as another tree, of another text: a column named
    // by such a text, and each name of it, print so too, and the query parses back to the same printing.
    [Theory]
    [InlineData("| stats count(*) as n by @Service | stats sum(if n > 1 and (n > 2 and n > 3) then n else 0) | stats max(sum(if n > 1 and (n > 2 and n > 3) then n else 0))")]
    [InlineData("| stats count(*) as n by @Service | stats sum(if n > 1 and (n > 2 and n > 3) then n else 0) by @Service | stats count(*) by sum(if n > 1 and (n > 2 and n > 3) then n else 0) | where sum(if n > 1 and (n > 2 and n > 3) then n else 0) > 0")]
    [InlineData("| stats sum(if Bytes > 1 and (Bytes > 2 and Bytes > 3) then 1 else 0) by @Service | fields sum(if Bytes > 1 and (Bytes > 2 and Bytes > 3) then 1 else 0), @Service | stats max(sum(if Bytes > 1 and (Bytes > 2 and Bytes > 3) then 1 else 0))")]
    [InlineData("| stats count(*) as n by @Service | stats sum(if n > 1 and (n > 2 and n > 3) then n else 0), sum(if (n > 1 and n > 2) and n > 3 then n else 0) | stats max(sum(if n > 1 and (n > 2 and n > 3) then n else 0)), max(sum(if (n > 1 and n > 2) and n > 3 then n else 0))")]
    [InlineData("| stats count(*) as n by @Service | stats count(if n > 1 or (n > 2 or n > 3) then 1 else null) by @Service | stats count(*) by count(if n > 1 or (n > 2 or n > 3) then 1 else null) | where count(if n > 1 or (n > 2 or n > 3) then 1 else null) > 0 | sort count(if n > 1 or (n > 2 or n > 3) then 1 else null)")]
    public void Names_of_columns_print_to_parse_again(string tql) => Prints_to_parse_again(tql);

    // A run longer than the parentheses a query may nest still prints flat, down its left side.
    [Fact]
    public void Long_runs_in_names_of_columns_print_flat()
    {
        var run = string.Join(" and ", Enumerable.Range(0, TqlParser.MaxDepth + 10).Select(i => $"n > {i}"));
        Prints_to_parse_again($"| stats count(*) as n by @Service | stats sum(if {run} then 1 else 0) by @Service | stats max(sum(if {run} then 1 else 0))");
    }

    private static void Prints_to_parse_again(string tql)
    {
        var query = TqlParser.ParseAggregate(tql);
        var text = query.ToQueryText();
        var again = TqlParser.ParseAggregate(text);
        Assert.Equal(query.ToString(), again.ToString());
        Assert.Equal(text, again.ToQueryText());
    }

    [Fact]
    public void Later_stats_are_counted_where_they_run()
    {
        // Their aggregates and keys, and each sort run (not one before a later stats without a limit), count.
        var one = TqlParser.ParseAggregate("| stats count(*) as n by @Service");
        var two = TqlParser.ParseAggregate("| stats count(*) as n by @Service | stats sum(n), max(n) by n % 2 as odd");
        var sorted = TqlParser.ParseAggregate("| stats count(*) as n by @Service | sort n | stats sum(n), max(n) by n % 2 as odd");
        var limited = TqlParser.ParseAggregate("| stats count(*) as n by @Service | sort n | limit 2 | stats sum(n), max(n) by n % 2 as odd");
        // sum(n) and max(n) 3 each, n % 2 5; the columns odd, sum(n), max(n) for @Service, n (2 each).
        Assert.Equal(one.Size() + 3 + 3 + 5 + 2, two.Size());
        Assert.Equal(two.Size(), sorted.Size());
        Assert.Equal(two.Size() + 3, limited.Size());
        Assert.True(ClickHouseDialect.UrlLengthBound(two) > ClickHouseDialect.UrlLengthBound(one));

        // Opus r1: the bound counts each top-N's limit too, which the SQL binds.
        foreach (var query in new[] { two, limited, TqlParser.ParseAggregate("| stats count(*) as n | limit 1 | stats sum(n) as s | limit 1 | stats count(*) | limit 1 | stats count(*)") })
        {
            var statement = SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1");
            Assert.True(ClickHouseDialect.UrlLengthBound(query) >= ClickHouseDialect.UrlLength(statement.Parameters));
        }
    }
}
