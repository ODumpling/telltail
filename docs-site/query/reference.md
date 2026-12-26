# Query language reference

TQL (TellTail query language) has three forms:

- A **filter** is a condition. It selects events on the Events page, in `GET /api/events`, live tail, signals and alert rules, and spans on the Traces page.
- An **aggregate query** starts with `select` and returns a table of numbers: charts on the Events page, dashboard panels and alert rules.
- A **piped query** is a filter followed by stages, each after a `|`, that compute, parse, look up, group, sort and pick columns: a table of the rows it makes, on the Events page and dashboard panels ([piped queries](#piped-queries)).

```tql
@Level >= 'Warning' and @Service = 'checkout' and Elapsed > 500
select count(*), percentile(Elapsed, 95) where @Service = 'checkout' group by time(5m)
Bytes / 1024 > 10 and Retries > MaxRetries
@Service = 'checkout' | stats count(*), percentile(Elapsed, 95) by time(5m)
```

Keywords (`and`, `or`, `not`, `true`, `false`, `null`, `like`, `ci_contains`, `matches`, `search`, `in`, `has`, `if`, `then`, `else`, `select`, `where`, `group`, `by`, `time`, `distinct`, `having`, `order`, `asc`, `desc`, `limit`, the stages of piped queries (`eval`, `parse`, `lookup`, `join`, `stats`, `sort`, `fields`) with `as`, `on`, `ci`, `left` and `inner`, and the aggregate names) and [function](#functions) names are case-insensitive. Property names are case-sensitive; built-in names (`@Level`) are not.

## Properties

### Built-in properties

Built-ins start with `@` and map to fixed fields of every event, span or metric data point.

| Built-in | Type | Applies to | Meaning |
| --- | --- | --- | --- |
| `@Timestamp` | date/time | all | When the event happened; a span's start; a data point's time. Compare with an ISO 8601 string or [`now()`](#now) |
| `@Level` | text | events | `Verbose`, `Debug`, `Information`, `Warning`, `Error` or `Fatal`. Ordering compares severity |
| `@Message` | text | events | The rendered message |
| `@MessageTemplate` | text | events | The message template |
| `@Exception` | text | events | Exception text; may be missing |
| `@EventType` | number | events | 32-bit hash of the message template |
| `@Pattern` | text | events | The [log pattern](/features/log-patterns): 16 lowercase hex digits naming the message template, or for an event without one its message with what varies masked; missing for events stored before patterns |
| `@Id` | UUID | events | The event's id. Compare with a UUID string |
| `@TraceId` | text | events, spans | Trace id (lowercase hex); may be missing |
| `@SpanId` | text | events, spans | Span id (lowercase hex); may be missing |
| `@Service` | text | all | Emitting service; may be missing |
| `@Environment` | text | all | Deployment environment; may be missing |
| `@ErrorGroup` | text | events, spans | [Error group](/features/error-groups) fingerprint (16 lowercase hex): events with an exception, spans with status `Error`; missing otherwise and on data stored before error grouping |
| `@Name` | text | spans, metrics | Span name; metric name |
| `@Kind` | text | spans | `Unspecified`, `Internal`, `Server`, `Client`, `Producer` or `Consumer` |
| `@Status` | text | spans | `Unset`, `Ok` or `Error` |
| `@Duration` | number | spans | Span duration in **milliseconds** |
| `@Resource.<key>` | text | all | A resource attribute, see below |

"Events" built-ins are for filters and aggregates over log events; "spans" built-ins only work in the [Traces](/features/traces) filter; "metrics" ones in [metric queries](#metric-queries). Using one in the wrong place is an error that lists the valid names.

### Attributes

Any other name is an event (or span) attribute:

```tql
Elapsed > 500
Http.Request.Path = '/api/orders'
```

A dotted path walks into objects: `Http.Request.Path` is key `Path` of object `Request` of attribute `Http`. A bare name segment is letters, digits and `_`, not starting with a digit. Quote any other name with backticks, one segment at a time:

```tql
`http.method` = 'GET'
Customer.`billing-address`.City = 'Oslo'
`a``b` = 1
`not` = 1
```

These name one attribute called `http.method`; key `City` of key `billing-address` of `Customer`; an attribute called ``a`b`` (double a backtick inside quotes); and an attribute called `not`, which unquoted would be the keyword. A quoted name is never a keyword.

The query editor quotes names this way when you click include/exclude in event details.

On the embedded store, each segment keeps its most frequent paths (top-level, or up to four keys deep such as `Client.Ip`) as typed columns, so filters and numeric aggregates on them don't parse the JSON; other paths match the same events, only slower. See [`Storage:ShreddedProperties`](/reference/configuration).

### Arrays

Square brackets right after a name step into an array:

```tql
Items[0].Sku = 'A-100'
Tags[?] = 'beta'
Items[*].Qty > 0
Orders[?].Items[?].Sku = 'A-100'
length(Tags) > 3
```

- **`[n]`** is the element at index `n`, counting from 0: `Items[0].Sku` is key `Sku` of the first element of `Items`. Write the index as digits without leading zeros, below 2147483647. Like a dotted key, it is missing when there is no such element (`Tags[5] = null` is true for a shorter array). `Items[0]` is the same as ``Items.`0` ``, so on an object it reads the key `0`.
- **`[?]`** is any element: the condition it is in (a comparison, `in`, a text match, `has()`, `starts_with()` or `ends_with()`) is true when it holds for at least one element. `Tags[?] = 'beta'` matches events whose `Tags` holds `'beta'`, and `Items[?].Qty > 10` those with an item of more than 10.
- **`[*]`** is every element: the condition is true when it holds for all of them. `Items[*].Qty > 0` matches events where every item has a quantity above 0 (not a missing or non-numeric one). An empty array holds any condition for every element, so `[*]` is true for one; add `length(Items) > 0` to leave those out.
- Each element compares as its own type, as an attribute does: `Tags[?] = 1` only matches a number element, and a missing key of an element (`Items[?].Qty` on an element without `Qty`) never compares true.
- A value that isn't an array (missing, text, an object) has no elements, so a condition on `[?]` or `[*]` is false for it, and with `not` true: `not Tags[?] = 'beta'` also matches events without `Tags`. `Tags[?] != 'beta'` is different: it matches events with an element other than `'beta'`.
- Each condition is tested on the elements by itself: `Items[?].Sku = 'A-100' and Items[?].Qty > 5` is true when some item is `A-100` and some item, maybe another one, has more than 5.
- Elements of elements nest: `Orders[?].Items[*].Qty > 0` is true when some order has only items with a quantity above 0, and `Matrix[?][?] = 3` when some row of `Matrix` holds 3.
- A condition can name one `[?]` or `[*]` path: `Items[?].Qty > Items[?].Min` is an error, while `Items[?].Qty > Items[0].Qty` compares each element with the first. `[?]` and `[*]` work in conditions (filters, an `if`'s condition, `where`, alerts and live tail); aggregates and `group by` take one value per event, so use an index there.
- `length(p)` of an attribute that is an array is its number of elements (see [Functions](#functions)).
- A condition on `[?]` or `[*]` reads each element of the array, so very large arrays (and elements of elements) make it slower; the query [limits](#limits) still apply.
- A bare `in` followed by `[` is the `in` operator (`x in['a']`), so quote an attribute called `in` to index it: ``` `in`[0] ```.

### Resource attributes

`@Resource.<key>` reads a resource attribute (OTLP resource attributes, or the `resource` object of JSON ingest). Everything after `@Resource.` is the key, dots included, so no backticks are needed:

```tql
@Resource.service.version = '1.4.2'
@Resource.host.name = 'box-1'
@Resource.`k8s pod` = 'api-0'
```

The key's dot-separated segments follow the attribute name rules: a segment that isn't a bare name (letters, digits and `_`, not starting with a digit) is quoted with backticks.

Resource values are always text and follow the usual rules: comparing with a number or boolean is false (so `!=` with one is true), and `= null` / `has()` test whether the key is present.

### Computed fields

`$name` reads a [computed field](/features/computed-fields): a value defined once in **Settings › Computed fields** and computed from each event when a query reads it, such as a user name picked out of the message with a regular expression. Nothing is stored, so it works on events ingested before the field was defined.

```tql
$user = 'alice'
$user in ['alice', 'bob'] and $kb > 10
$route like '/api/%'
select count(*), avg($kb) group by $user
```

- **Anywhere a property goes:** comparisons, `in`, `like`, `ci_contains`, `matches`, `search`, `has()`, arithmetic, functions, `if`, aggregates and `group by`, in searches, live tail, signals, dashboards and alert rules. A result column is named after it (`$user`).
- **Its value is its definition's.** A field defined as a property (`Http.Route`) is that property, with its type and rules. A field defined as an expression has the expression's type, a number or text: comparing it with a value of the other type is an error, and a comparison is false when it has no value (`extract()` that doesn't match, an attribute that is missing or of another type), so `!=` is then true and `= null` / `has()` test whether it has one.
- **Names** are letters, digits and `_`, not starting with a digit, and match ignoring case (`$User` is `$user`). `$` followed by anything else is an error, and a computed field has no keys or elements (`$user.name`, `$tags[0]`).
- **Not everywhere:** span filters, ingest filters, event forwarding and retention rules can't use them (a definition change would quietly change what is dropped, sent or deleted), and a definition can't use another computed field.
- An unknown name is an error, and so is a field whose stored definition no longer parses.

### Dashboard variables

`{{name}}` stands for the value(s) of a [dashboard variable](/features/dashboards-alerts#variables), chosen above the dashboard's panels. It goes after a comparison operator, `in` or `not in`, or a text operator:

```tql
select count(*) where @Service = {{service}} group by time(5m)
select count(*) where @Service in {{service}} and @Environment = {{env}} group by @Level
select count(*) where StatusCode >= {{min_status}} and @Message ci_contains {{search}}
```

- **Values, never query text.** Each value becomes a literal of the parsed query, sent to the store as a bound parameter like any value written in quotes: a value such as `x' or 1=1` is only ever compared as that text. Values are text; one that reads as a TQL number (`500`, `-1.5`) also compares as that number where the other side can hold one (an attribute, `@EventType`, arithmetic), and `true`/`false` also as a boolean where it can hold one: `StatusCode = {{status}}` with `500` is `StatusCode in [500, '500']`. An ordering (`<`, `>=`, ...) uses the number when the value reads as one.
- **Several values:** `=` and `in` match any of them, `!=` and `not in` none of them, `like`, `ci_contains`, `matches` and `search` any of them. An ordering takes one value.
- **All** (or no value) is no filter: every comparison on the variable is left out of the query, as if it weren't written, whatever its operator, so one dashboard can show every service or one. `@Service in {{service}} and @Level = 'Error'` is `@Level = 'Error'`, and so is `@Service in {{service}} or @Level = 'Error'`. Under `not` it stays left out: `not (@Service = {{service}})` and `@Service != {{service}}` are both no filter, and `not (@Service = {{service}} or @Level = 'Error')` is `not (@Level = 'Error')`, the same as `@Service != {{service}} and not @Level = 'Error'`. A `where` or `having` left with nothing has none.
- **All inside `if`:** an `if ... then ... else` whose condition is left with nothing is always its `then` value: `sum(if @Service = {{service}} then Elapsed else 0)` is `sum(Elapsed + 0)` (`+ 0` keeps a text `Elapsed` out, as the `if` did), and `sum(if @Service = {{service}} then 1 else 0)` counts every event. Where the `then` value can't be written on its own (`sum(1)`, `group by 'a'`, `null`), the `if` stays, with a condition that is always true, named as written (the result column of `sum(if @Service = {{service}} then 1 else 0)` is `sum(if (@Service = {{service}}) then 1 else 0)`); such a query runs, but can't be opened in Events with the values written in (the panel offers no link). A condition only partly on the variable is the rest of it, but is named as written too: the columns of `sum(if @Service = {{service}} and @Level = 'Error' then 1 else 0)` and `sum(if @Environment = {{env}} and @Level = 'Error' then 1 else 0)` are two, as they are with values, and both count errors. Opened in Events with the values written in, such a column is the rest of it, so it would read as another (the two above as one, listed twice): a [piped query](#piped-queries) names each with `as`, a name the query doesn't use (`column_1`, `column_2`, ...), and its uses in later stages by that name; a `select` query can't, and offers no link when two columns would be one.
- **Checked as with a value.** A comparison on an All variable is left out only if some value makes it one TQL takes: `@Timestamp like {{v}}`, `'abc' = {{v}}` or `having @Service = {{v}}` fail with any value, so they fail with All too, and saving a dashboard (which checks panel queries with every variable All) refuses them. In `order by`, a comparison may be part of a group key (`group by if @Level = {{v}} then 'hit' else 'miss' order by if @Level = {{v}} then 'hit' else 'miss'`); otherwise it is of aggregates only, as in `having`.
- **Saving checks the starting values.** Saving also checks each panel query with the values the dashboard starts with, all together (the other variables All): each variable's default (all its values, for one that takes several), and, for a fixed list with neither a default nor All, its first option. So with `prod` as the default, or listed first in a list without All, `@Timestamp = {{v}}` is refused, whatever else is listed. A variable that starts on All (a text or query variable without a default, or a list with All and no default) is checked only with All, each comparison on its own: `@Timestamp = {{v}} and @Id = {{v}}` saves, though no one value suits both. What saving can't check fails when the panel runs, as a `400` the panel shows in place of its chart: another of a list's options, text typed in, the values a query variable loads (one with neither a default nor All starts on its first loaded value, which isn't checked), and values chosen that take the query past the size limit below.
- **The query as run** is the query with the values written in, and it is what a panel opens in Events: it always parses again on its own, giving the same result. One that can't be (longer than a query can be, 4096 characters, or an `if` kept as above) can't be opened, so the panel offers no link. Result columns are named from it, so a column such as `sum(if (@Service = 'api') then Elapsed else 0)` changes name with the value (a chart's legend too).
- **Size:** variables add at most 1024 values and 32768 characters to one query, counting each value every time the query uses its variable (a value that also compares as a number or boolean twice), and, for `like`, `ci_contains`, `matches`, `search` and comparisons that can't be one `in` list, the other side again for each value. A query past that is refused (`400`), before it runs.
- **Numbers** are read as TQL reads them: `00012` is the number 12 (and matches 12), and a number too small for a double, such as `1e-400`, is 0 (each also compares as the text given where the other side can hold text).
- **Names** are ASCII letters, digits and `_`, not starting with a digit, at most 64 characters, matched ignoring case (a query that names a variable `{{Env}}` prints it by its own name, `{{env}}`); spaces (not tabs or line breaks) inside the braces are allowed (`{{ service }}`). A variable stands on its own: not on the left of a comparison, in arithmetic, a function, a list (`in [...]`), `select` or `group by`.
- **Dashboards only.** Panel queries and query variables can use them; searches, live tail, signals and alert rules can't (`{{name}}` there is an error), so a saved filter never depends on a value chosen in someone's browser. A dashboard's [ad-hoc filters](/features/dashboards-alerts#ad-hoc-filters) are bound the same way.

## Values

| Literal | Examples |
| --- | --- |
| String | `'text'` or `"text"`; double the quote to include it: `'it''s'` |
| Number | `42`, `-1.5`, `.5`, `1e3`. Compared as 64-bit floating point, except that an integer written as digits (no decimal point or exponent, at most 20 digits after leading zeros) compares exactly with a stored integer in the 64-bit integer range (−2^63 to 2^64 − 1): `n = 9007199254740993` doesn't match `9007199254740992`. Against a non-integer stored number (`9007199254740992.0` too), a stored number outside that range, or a number written with a decimal point or exponent (`9.007199254740993e15`, which rounds to `9007199254740992`), it is a 64-bit floating-point comparison. Every store reads a number written in a query as the double nearest to it, subnormal ones (closer to 0 than about 2.2e-308, such as `5e-324`) too |
| Boolean | `true`, `false` |
| Null | `null` |

`@Timestamp` takes an ISO 8601 date or date/time string that starts with the date (`'2026-12-03'`, `'2026-12-03T10:00:00Z'`, `'2026-12-03 10:00:00+02:00'`); no offset means UTC, or [`now()`](#now) (`@Timestamp > now() - 1h`). `@Id` takes a UUID string. `@EventType` and `@Duration` take numbers. Other text built-ins take strings.

## Comparisons

| Operator | Meaning |
| --- | --- |
| `=` | Equal |
| `!=`, `<>` | Not equal: exactly `not (... = ...)` |
| `<`, `<=`, `>`, `>=` | Ordering (numbers, text, dates; `@Level` by severity) |
| `p in [v1, v2, ...]` | Equal to any of the values: exactly `p = v1 or p = v2 or ...`; see [Lists](#lists) |
| `p not in [v1, v2, ...]` | Equal to none of them: exactly `not (p in [...])` |

In `=`, `!=` and ordering comparisons the property can be on either side (`500 < Elapsed` is `Elapsed > 500`); `in` takes the property first. Either side can also be another property or an expression; see [Comparing two values](#comparing-two-values). Chaining comparisons (`1 < a < 5`) is an error.

Rules shared by every storage backend:

- A comparison on a **missing** property, or a value of **another type** than the literal, is false. `Elapsed > 500` only matches numeric `Elapsed`; `UserId = '42'` doesn't match the number `42`.
- `!=` is the negation of `=`, so it also matches events without the property.
- `= null` matches a missing or null property; `!= null` matches a present, non-null one. `null` and booleans only work with `=` and `!=`.
- `@Level = 'Error'` is an exact, case-sensitive match on the stored level. `@Level >= 'Warning'` compares severity (Verbose < Debug < Information < Warning < Error < Fatal); its value must be one of those six names (any case), and a stored level outside that scale never satisfies an ordering.
- With `=` and `!=`, known `@Status` and `@Kind` names match in any case (`@Status = 'error'` works). Ordering compares the stored names as text, and text operators keep their usual case rules.

### Lists

```tql
@Level in ['Error', 'Fatal']
StatusCode not in [200, 204, 304]
UserId in ['42', 42, null]
@Status in ['error', 'unset']
```

Each value follows the rules of `=` above: a missing property or a value of another type doesn't match it (`StatusCode in [200]` doesn't match the text `'200'`, so mix types to match both), `null` matches a missing or null property, and built-ins take the same values as with `=` (`@Timestamp` a date string, `@Id` a UUID string, `@Status` and `@Kind` names in any case; `@Level` is exact). So `not in` also matches events without the property, unless the list has `null`.

Values are strings, numbers, `true`, `false` and `null`, separated by commas; not properties. A list has at least one value and at most 256. `in` is only an operator after a property, so attributes can still be called `in`.

### Comparing two values

```tql
Retries > MaxRetries
@Service != @Resource.service.name
Bytes / 1024 > 10
Elapsed > Timeout * 2
```

Two properties, or a property and an expression, compare when both hold a value of the **same type**: numbers as numbers, text by code point, booleans with `=` and `!=` only. As with a value, a missing or null side, or values of different types (`Retries = '3'` against the number `3`), is false, and `!=` is exactly `not (... = ...)`. `@Level` compares as its exact, case-sensitive text with `=` and `!=` (its severity order needs a level name, so ordering it, or an `if` that can give it, is an error); `@Timestamp` and `@Id` only compare with their strings.

Numbers compare as 64-bit floating point here (unlike a property compared with a number), so integers beyond 2^53 (9007199254740992) that differ can compare equal.

`expression = null` is true when the expression has no value (`Bytes / 1024 = null` for an event without a numeric `Bytes`). Comparing a value with something that can never hold its type, such as `Bytes / 1024 > 'x'` or `@Service = 1 + 1`, is an error.

## Arithmetic

| Operator | Meaning |
| --- | --- |
| `+` | Add |
| `-` | Subtract; before a value, negate (`-Elapsed`) |
| `*` | Multiply |
| `/` | Divide |
| `%` | Remainder: `a % b` is `a - b * trunc(a / b)` in floating point, so its sign is the left side's (`-7 % 3` is `-1`, `5.5 % 2` is `1.5`, `1 % 0.1` is `0`). Rounding can make it slightly off, or even of the other sign, for fractions (`0.7 % 0.01` is just below 0) and when `a / b` is beyond 2^53; it is infinite when `a / b` overflows (`1e300 % 1e-300`) |

```tql
Bytes / 1024 > 10
(Elapsed - QueueTime) * 2 > 1000
@EventType % 2 = 1
```

Arithmetic works on numbers, as 64-bit floating point. Its result is **null** when either side isn't a number (a missing or null property, text, a boolean), when dividing by zero with `/` or `%`, and when the result is not a number (infinity minus infinity, or `%` with an infinite side); a result too large for a double is infinity. A comparison with null is false, so `Bytes / 0 > 1` matches nothing, and `Bytes / 0 = null` everything. Attributes, `@EventType`, `@Duration`, numbers and `if` can be operands; text built-ins, resource attributes and other literals are an error.

`*`, `/` and `%` bind tighter than `+` and `-`, and all are left-associative: `a - b - c` is `(a - b) - c`.

## Conditionals

`if <condition> then <a> else <b>` is `a` for an event the condition matches and `b` for any other:

```tql
if @Level = 'Error' then 1 else 0 = 1
(if has(Region) then Region else 'unknown') = 'eu'
if Retries > 0 then Retries * Delay else 0 > 5000
```

The condition is any filter. The branches are values (properties, literals, arithmetic or another `if`), not conditions. Both branches have **one type**: the type of the branches that have a fixed one (a literal other than `null`, arithmetic, a built-in), so `if x then 'a' else 1` is an error, and an attribute branch is read as that type (`if c then Elapsed else 0` is null where `Elapsed` is text). An `if` whose branches are only attributes or `null` takes its type from where it is used: a number in arithmetic and numeric aggregates, or the other side's type in a comparison with a value. Compared with an attribute, counted or grouped by, it is an error; make one branch a value or arithmetic (`then Retries + 0`).

The branches extend over arithmetic but not comparisons: `if c then 1 else 2 > 1` compares the whole `if` with 1, and `if c then 1 else 2 + 3` adds 3 to the else branch only. Put an `if` in parentheses to add to it. `if` is only a keyword where a value starts and a condition follows, so attributes can still be called `if`, `then` or `else` (`if = 1`, `` `if` - 1 > 0 ``); quote `then` and `else` with backticks inside a condition (`` if `then` = 1 then ... ``).

## Text matching

| Operator | Meaning |
| --- | --- |
| `p like 'pattern'` | Case-sensitive match of the **whole** value. `%` matches any run of characters (including none); every other character, `_` and `\` included, matches itself |
| `p ci_contains 'text'` | Case-insensitive substring match; no wildcards |
| `p matches 'regex'` | Regular expression found **anywhere** in the value (anchor with `^` and `$`); see [Regular expressions](#regular-expressions) |
| `p search 'words'` | Word search: every word, phrase, prefix or fuzzy word of the text is found as **whole words** of the value, ignoring case; see [Word search](#word-search) |
| `'text'` on its own | Message search: `@Message ci_contains 'text'` (on spans: `@Name ci_contains 'text'`) |

```tql
Path like '/api/%'
@Exception ci_contains 'timeout'
'payment failed'
RequestPath matches '^/api/v\d+/orders/'
@Message search 'card "payment declined" retr*'
```

Text operators work on text built-ins and string attributes; non-text built-ins (`@Timestamp`, `@EventType`, `@Id`, `@Duration`) are an error, and a non-string attribute value never matches.

`ci_contains` lower-cases both sides one character at a time (`ß` stays `ß`; `İ` becomes `i`) with the store's Unicode data, which live tail uses too: a letter cased only in a newer Unicode version than the store knows (such as Garay on the embedded store) matches only itself. On ClickHouse, the data comes with the server version; live tail reads it the first time it needs it, so restart TellTail after upgrading ClickHouse, and keep every server behind one connection string on the same version.

### Word search

`search` finds words rather than text: `@Message search 'time'` matches `Request timed out at 10:00` only if `time` is a word of it, and not because of `timed` or `timeout`.

```tql
@Message search 'timeout'
@Message search 'card declined'
@Message search '"card declined" retr*'
@Message search 'timout~ paymnt~1'
@Exception search 'NullReferenceException' and not @Message search 'health*'
Http.Path search 'orders'
```

- **Words:** the value and the search text are lower-cased as `ci_contains` lower-cases them, then split into words: a word is a run of letters, marks, digits and `_` (Unicode categories L, M and N), and everything else (spaces, punctuation, symbols) separates words. `user_id` is one word, `card-declined` two, `Ünïcödé` one.
- **Terms:** the search text is terms separated by spaces, and **every** term must match (use `or` between two searches for either). A term is:
  - **a word**, `declined`: a word of the value equal to it. Punctuation in a term splits it into words that must follow each other, as in a phrase: `card-declined` and `card.declined` are the phrase `"card declined"`.
  - **a phrase** in double quotes, `"card declined"`: its words one after another in the value, separated by anything but other words (`Card declined`, `card-declined`, `card, declined`; not `card was declined` or `declined card`). In a TQL string in double quotes, double each quote: `@Message search """card declined"""`.
  - **a prefix**, a word or phrase ending in `*`, `retr*` or `"card decl*"`: the last word only has to start a word of the value (`retry`, `retrying`). Anywhere else, `*` is punctuation.
  - **a fuzzy word**, ending in `~`, `~1` or `~2`: a word of the value at most that many single-character edits away (each character inserted, deleted or replaced is one; `timout~1` matches `timeout` and `timout`). `~` alone allows none for a word of 1 or 2 characters, 1 for 3 to 5 and 2 for longer ones. A fuzzy term is one word of at most 32 characters, with fewer edits than it has characters.
- **Errors:** an empty search, a term without letters or digits (`'--'`), a phrase without its closing `"`, a quote in the middle of a term, `~` on a phrase or after `*`, more than 2 edits and more than 16 terms are errors.
- **Speed:** each term's ASCII letters and digits are looked for as text first, so only values that have them are split into words. On the embedded store, a search of `@Message` also skips the segments whose [token bloom sidecar](/reference/configuration#storage) proves none of a term's words of 4 characters or more is in any message (fuzzy words can't rule a segment out). Fuzzy words compare every word of each value, so they are the slowest.
- **Unicode:** each store and live tail tell letters, marks and digits apart with their own Unicode data, as for `\p{L}` in a [regular expression](#regular-expressions), so they can split words differently around characters only a newer Unicode version classifies.
- **Relevance:** the Events page, `GET /api/events?order=relevance` and `telltail search --relevance` can put the best matches of a filter's word searches first; see [`GET /api/events`](/reference/api#events-and-queries).

### Regular expressions

`matches` takes [RE2 syntax](https://github.com/google/re2/wiki/Syntax), the same in stored queries and live tail. TQL strings have no backslash escapes, so write the pattern as is: `'\d+'` is the regex `\d+`; double a quote to include it (`'it''s'`).

```tql
Code matches '^ERR-\d{4}$'
@Message matches '(?i)timed? ?out'
@Exception matches '(?s)TimeoutException.*at Checkout\.'
@Resource.host.name matches '^web-[0-9]+$'
```

- **Search:** true when the pattern matches anywhere in the value. `^` and `$` match only at its start and end (`$` not before a final `\n`).
- **Flags:** `(?i)` case-insensitive, `(?s)` lets `.` match `\n` (by default it doesn't), `(?m)` makes `^` and `$` match around each `\n` (only LF counts as a line break, not `\r`); also scoped, as `(?i:...)`, or turned off, as `(?-i)`. `(?U)` (ungreedy) makes repeats lazy (and a `?` after one greedy): it changes what [`extract()`](#functions) picks out, never whether a value matches.
- **Characters:** `.` and classes match one Unicode code point (`😀` is one). `\d`, `\w`, `\s` and `\b` are ASCII (`\d` is `[0-9]`); use `\p{L}`, `\p{Nd}` (and other general categories, `\pL`, `\P{L}`) for Unicode. `[[:alpha:]]`-style classes are ASCII too. `[^a]`, `\D`, `\W` and `\S` match `\n`.
- **Escapes:** `\` before any punctuation matches it literally (`\.`, `\(`, `\{`, `\\`). `\t`, `\n`, `\r`, `\f`, `\v`, `\a`, `\x41`, `\x{1F600}`.
- **Case-insensitive** matching uses simple Unicode case folding: `(?i)k` also matches the Kelvin sign `K` (U+212A) and `(?i)σ` all three sigmas, but `(?i)ß` never matches `ss`, and Turkish dotted/dotless `İ` and `ı` don't fold to `i`/`I`.
- **Not supported** (an error): backreferences (`\1`), lookahead and lookbehind, atomic and named groups, `\Q...\E`, octal escapes, a repeat with nothing before it (`*a`), on an anchor (`^*`) or right after another (`a**`), `{` that isn't a repeat (`a{x`, `a{02}`; write `\{`). Of Unicode classes, only general categories are supported: not scripts (`\p{Greek}`) and not `\p{C}` (use `\p{Cc}`, `\p{Cf}` or `\p{Co}`).
- **Size:** a repeat count is at most 1000 (`{n,m}`), and so is the product of nested ones (`(a{10}){100}`); a pattern whose compiled form would be too large (such as a Unicode class repeated more than about 100 times, `\p{L}{200}`) is an error. Stores match in time linear in the value's length, so no pattern can hang a query.
- **Differences:** Unicode categories and case folding come from each engine's Unicode tables (the embedded store's, ClickHouse's and live tail's are different versions), so they can disagree on newer or unusual characters: for example ClickHouse folds the ligatures `ﬅ` and `ﬆ` together under `(?i)` and the embedded store doesn't. Live tail runs .NET's regex engine and, if a value takes it more than 20 ms (a pattern like `(a+)+$`), finishes that value, and from then on the pattern, with .NET's linear-time engine; a value that takes longer than 250 ms there (only possible for very large values), or a pattern too large for that engine (a few dozen repeats of a Unicode class can be), counts as not matching, and `extract()` gives null for it. After such a timeout, live tail's `\b` and `\B` also count non-ASCII letters, digits and marks as word characters (elsewhere only `[0-9A-Za-z_]` are), and `extract()` of a group inside a repeat (`(\d)+`) can pick another of its iterations than the stores do. `extract()` refuses a pattern with a capturing group that can match empty text inside a repeat that can match empty text and run more than once (`([a-z]*)+`), as the engines pick out different text on many of them (see [functions](#functions)).

## has()

`has(p)` is true when the property is present and not null; exactly `p != null`.

```tql
has(@Exception)
not has(UserId)
```

## Functions

| Function | Result |
| --- | --- |
| `starts_with(text, prefix)` | A condition: `text` starts with `prefix` |
| `ends_with(text, suffix)` | A condition: `text` ends with `suffix` |
| `lower(text)` | `text` in lower case |
| `upper(text)` | `text` in upper case |
| `length(text)` | The number of characters in `text`; of an attribute that is an array, its number of elements |
| `substring(text, start, length)` | Up to `length` characters of `text` from `start` (0 is the first); without `length`, all the rest. Empty past the end |
| `index_of(text, search)` | Where `search` first starts in `text` (0 is the first character); -1 when it isn't there, 0 when it is empty |
| `hour_of_day(@Timestamp)` | The hour, 0 to 23, in UTC |
| `day_of_week(@Timestamp)` | The day of the week, 0 (Sunday) to 6 (Saturday), in UTC |
| `typeof(p)` | The JSON type of attribute `p`: `'string'`, `'number'`, `'boolean'`, `'null'`, `'object'` or `'array'`; null when it is missing |
| `extract(text, 'regex')` | The text a [regular expression](#regular-expressions) picks out of `text`: of its first match, the first capturing group `(...)`, or the whole match when it has none; null when it doesn't match |
| `to_number(text)` | The number `text` spells: digits, with an optional leading `-`, fraction (`.` and digits) and exponent (`e3`, `E-2`), and nothing else (`'42'`, `'-1.5e3'`); null for anything else (`' 42'`, `'+1'`, `'.5'`, `'0x1F'`, `'inf'`) and for a number too large to hold. The text is read to the nearest double on every store and in Live mode, as a number written in the query itself is (see [Values](#values)) |
| `to_text(value)` | `value` as text, written the same on every store and in Live mode: text as it is; `true` or `false`; a whole number by its digits (`404`, and `404.0` and `4.04e2` as `404`); any other number to at most 6 decimals, rounded half away from zero, without trailing zeros or an exponent (`0.1 + 0.2` as `0.3`, `2.5e-7` as `0`). Null for a missing value, `null`, an object or array, and a whole number past the 64-bit range (`1e20`). `value` is an attribute, a number or text: a property, an expression or a column after [`stats`](#piped-queries), not a literal, `@Timestamp`, `@Id`, a `time()` column or a condition |
| `now()` | The current time, to compare with `@Timestamp`; see [now()](#now) |

```tql
starts_with(Path, '/api/') and not ends_with(Path, '.png')
lower(@Service) = 'checkout'
length(@Message) > 1000
substring(Code, 0, 3) = 'ERR'
index_of(UserAgent, 'bot') >= 0
hour_of_day(@Timestamp) >= 22 or hour_of_day(@Timestamp) < 6
typeof(Elapsed) = 'string'
extract(@Message, 'order (\d+)') = '1042'
to_number(extract(@Message, 'took (\d+)ms')) > 500
to_text(StatusCode) = '404'
@Timestamp > now() - 15m
```

- **Text arguments** are anything that can hold text: a text built-in, an attribute, a resource attribute, a string, another text function or an `if`. A number, boolean or `null` argument is an error. Like a comparison, a function of a missing value, or of an attribute that isn't text, has no value (null), so `length(Code) > 3` is false and `length(Code) = null` true for an event without a text `Code`; `starts_with` and `ends_with` are then false.
- **Characters** are Unicode code points: `😀` is one, and `é` written as `e` plus a combining accent is two. `starts_with`, `ends_with` and `index_of` compare them exactly (case-sensitive); use `lower()` on both sides to ignore case, or `ci_contains`.
- **`lower` and `upper`** change case one character at a time with the store's Unicode data, as `ci_contains` does, and live tail does the same: the embedded store maps each character to one (`ß` upper-cases to `ẞ`); ClickHouse uses the server's data, which may map a character to several. A letter cased only in a newer Unicode version than the store knows stays as it is.
- **`substring`** takes its start and length as whole numbers written in the query (0 or more), not expressions.
- **`hour_of_day` and `day_of_week`** take `@Timestamp` (a span's start on the Traces page) and count in UTC. Group by them to see when events happen: `select count(*) group by hour_of_day(@Timestamp)`.
- **`extract`** takes its pattern as a quoted string written in the query, with the syntax of `matches`. The match is the leftmost one, chosen as the stores and live tail both choose it: alternatives in order, each repeat taking as much as it can (as little with `*?`, `+?`, `??` or `(?U)`). Groups are numbered by their `(`, and `(?:...)` doesn't count; a group that took no part in the match (`(a)|b` on `b`) gives `''`. The result is text, so compare it with strings (`extract(@Message, 'took (\d+) ms') = '12'`); to reuse it, define a [computed field](#computed-fields). A capturing group that can match empty text can't be inside a repeat (`*`, `+`, `{n,}` or `{n,m}` with m over 1) that can match empty text and run more than once, as in `([a-z]*)+=`, `(a?)+`, `(x|)*` or `(?:b|(\b))+`: on many such patterns the stores keep the group's last non-empty text and live tail its last, empty, one, so every such pattern is an error, whether or not it would pick out different text. Give the group at least one character (`([a-z]+)+=`), put the repeat inside it (`((?:[a-z]*)+)=`), or use `(?:...)`; under `?` such a group is fine (`user(?:=(\w*))?`), and so is one in a repeat that can't match empty text (`(?:(a?)b)+`). Not to be confused with a [parsing pipeline](/ingest/pipelines)'s `extract` processor, which stores fields on events as they arrive.
- **`to_number`** reads text as a number, so what `extract()` or a [`parse`](#fields) stage picks out can be compared, added up and averaged as one: `avg(to_number(extract(@Message, 'took (\d+)ms')))`. An attribute that holds a number is one already; `to_number` of it is null, as of any value that isn't text.
- **`to_text`** is the other way: a number as text, to look it up (a [`lookup`](#fields) stage applies it by itself), group by it with text, or compare it with text (`to_text(StatusCode) = '404'`). An integer stored as one (no `.` or exponent) of the 64-bit range keeps all its digits (`9007199254740993`, `18446744073709551615`); any other number is read as a double first, so `9007199254740993.0` is `9007199254740992`. Its fraction is worked out with whole numbers, `floor(fraction × 1000000 + 0.5)` millionths, so every store gives the same text (`1.0000005` may round either way, but the same way everywhere).
- **`typeof`** takes an attribute; built-ins and resource attributes have fixed types. `typeof(p) = null` matches events without `p`, and `typeof(p) = 'null'` events where it is JSON `null`. A number too large for 64 bits is still a `'number'`.
- Functions are values like properties: compare them, do arithmetic with numeric ones, use them in `if`, aggregate, count and group by them. `like`, `ci_contains`, `matches` and `in` take a property, not a function (`starts_with(lower(Path), '/api')` rather than `lower(Path) like '/api%'`).
- A name is only a function when `(` follows it and it isn't quoted, so attributes can still be called `length` or `lower` (`length = 1`).

### now()

`now()` is the time the query runs. Add or subtract durations (a whole number with a unit: `s`, `m`, `h` or `d`) to get another time, up to 36525 days either way (checked after each step):

```tql
@Timestamp > now() - 1h
@Timestamp < now() - 7d
@Timestamp >= now() - 1d + 30m
```

`now()` only compares with `@Timestamp` (with any comparison operator); it is an error anywhere else, such as in a list, an `if` or arithmetic other than `+` or `-` a duration. A search, aggregate, saved signal or alert rule reads the clock each time it runs, and live tail each time it tests an event, so `@Timestamp > now() - 5m` there drops events that arrive more than 5 minutes late. The page's time range still applies on top.

## Combining conditions

`and`, `or`, `not` and parentheses. Precedence, loosest first: `or`, `and`, `not`, comparisons, `+` and `-`, `*`, `/` and `%`, a leading `-`.

```tql
@Level = 'Fatal' or @Level = 'Error' and @Service = 'api'
(@Level = 'Error' or @Level = 'Fatal') and @Service = 'api'
not (@Service = 'api' or has(@Exception))
```

The first query is every `Fatal` event plus `api`'s `Error` events, because `and` binds tighter than `or`. TQL has no comments.

## Aggregate queries

```text
select <aggregate>, ... [where <filter>] [group by <key>, ...] [having <condition>] [order by <key> [asc|desc], ...] [limit <n>]
```

### Aggregates

| Aggregate | Result |
| --- | --- |
| `count(*)` | Matching events |
| `count(p)` | Events where `p` is present and not null |
| `count(distinct p)` | Distinct non-null values of `p` |
| `sum(p)` | Sum of numeric values of `p` |
| `avg(p)` | Average of numeric values of `p` |
| `min(p)` | Smallest numeric value of `p` |
| `max(p)` | Largest numeric value of `p` |
| `percentile(p, n)` | The n-th percentile (0 to 100) of numeric values of `p`, interpolated between values |
| `first(p)` | `p` in the earliest event (by `@Timestamp`) where it is present and not null |
| `last(p)` | `p` in the latest event (by `@Timestamp`) where it is present and not null |

`count` takes any property, built-ins included. `sum`, `avg`, `min`, `max` and `percentile` take an attribute (not a built-in) and only see its numeric values (strings and other types are skipped); they are null when there are none.

`first` and `last` take a property (not `@Timestamp` or `@Id`) or a number or text expression, and return its value as it is, of any type, like a [group by](#group-by) key: `last(@Message)` is text, `last(Status)` an attribute's JSON value, `last(Bytes / 1024)` a number. Events at the same time are ordered by `@Id`, as in the event list. They are null when no event has a value.

Every aggregate also takes an [expression](#arithmetic): numeric aggregates a number expression, `count`, `count(distinct ...)`, `first` and `last` a number or text one. Events where it is null are skipped, and so, for counts, are infinite ones. To aggregate a condition, make it a number: `sum(if Status >= 500 then 1 else 0)`.

```tql
select sum(Bytes / 1024), avg(Elapsed - QueueTime) group by @Service
select sum(if @Level = 'Error' then 1 else 0), count(*) group by time(5m)
select count(distinct if Status >= 500 then @Service else null)
```

### where

An ordinary [filter](#comparisons) that selects the events to aggregate. Without it, every event in the time range counts.

### group by

| Key | Groups by |
| --- | --- |
| `time(<width>)` | Fixed-width buckets of `@Timestamp`. Width is a whole number with a unit: `s`, `m`, `h` or `d` (`30s`, `5m`, `1h`, `7d`), from 1 second to 366 days. One `time()` per query |
| a property | Its value. Events without it form one group whose key is null |
| an expression | Its value, a number or text: `Bytes / 1024`, `if Status >= 500 then 'error' else 'ok'`, `hour_of_day(@Timestamp)`. Events where it is null or infinite form one group whose key is null; `-0` groups with `0` |

Equal numbers form one group, `count(distinct ...)` counts them once, and their key is the same on every storage backend: `1`, `1.0` and `1e0` are all `1`. An integer in the 64-bit range keeps all its digits (`9007199254740993` and `9007199254740992` are two groups). Any other number, a larger integer included, is keyed by its 64-bit floating-point value (`1.50` is `1.5`, `1e300` is `1E+300`). A number and a string are different keys (`1` and `'1'`).

`@Timestamp` (use `time()`) and `@Id` can't be grouped by. Without `group by`, the result is exactly one row (or none, if `having` rules it out).

### having

A condition on each group's aggregates: groups for which it isn't true are left out. It compares aggregates, with [arithmetic](#arithmetic), `if` and [functions](#functions), and joins comparisons with `and`, `or` and `not`. The aggregates needn't be selected. Conditions on events, such as `@Level = 'Error'`, go in `where`. `first()` and `last()` can be used only when their argument is a number (a number expression such as `last(Bytes / 1024)`, or `@EventType`): an attribute's value needn't be a number, and text never is.

```tql
select count(*) group by @Service having count(*) > 100
select avg(Elapsed) group by `http.route` having max(Elapsed) > 1000 and count(*) >= 10
select count(*) group by @Service having sum(if @Level = 'Error' then 1 else 0) / count(*) > 0.05
```

### order by

Sorts the rows, by one key or more (up to the [limit](#limits)), each `asc` (the default) or `desc`. A key is:

- a `group by` key, written as in `group by` (`@Service`, `time(5m)`, `Bytes / 1024`);
- an aggregate, selected or not (`count(*)`, `percentile(Elapsed, 95)`), or a number expression of aggregates (`sum(Bytes) / count(*)`). `first()` and `last()` of a number like any aggregate; of an attribute or text, only on their own, and only when selected. A key that is text or `true`/`false` (`if count(*) > 1 then 'a' else 'b'`) is refused.

Nulls come last either way, with infinite aggregates (such as an overflowing `sum`), which show as null. Attribute values (JSON) sort numbers by value first, then the rest by their JSON text. Rows that tie on every key keep the default order (see [Results](#results)).

### limit

The most rows to return, from 1 to 10000: with `order by`, `limit 10` is the top 10. Unlike the request's own row cap, a `limit` doesn't mark the result `truncated`.

```tql
select avg(Elapsed), count(*) group by `http.route` order by avg(Elapsed) desc limit 10
select count(*) group by @Service, @Level order by @Service, count(*) desc
select last(@Message), count(*) where @Level = 'Error' group by @Service order by count(*) desc limit 5
```

### Results

One column per group key (in order), then one per aggregate (in order; `having` and `order by` add none), named by their TQL text (`time(5m)`, `@Service`, `count(*)`, `percentile(Elapsed, 95)`). Expressions are named in a canonical form with conditions in parentheses: `select sum(Bytes/1024)` gives `sum(Bytes / 1024)`, and `if @Level = 'Error' then 1 else 0` gives `if (@Level = 'Error') then 1 else 0`. A name may not appear twice. Column types:

| Type | Holds |
| --- | --- |
| `time` | A bucket's start (UTC) |
| `string` | A text built-in, resource attribute or text expression; null when missing |
| `number` | An aggregate, `@EventType` or a number expression; null when there is nothing to aggregate |
| `json` | An attribute's JSON value; null when missing or null |

`first()` and `last()` columns take their argument's type (`string`, `number` or `json`); every other aggregate is a `number`.

Without `order by`, rows are ordered by time bucket (oldest first), then by the first aggregate (largest first; a JSON one's numbers before its other values, as in [order by](#order-by)), then by the other keys; with it, this order breaks ties. Results are capped (see [limits](#limits)); `truncated` says when more rows matched than the cap (not the query's `limit`).

```tql
select count(*) group by time(1h), @Level
select count(distinct UserId) where @Service = 'web'
select avg(Elapsed), max(Elapsed) where has(Elapsed) group by `http.route`
select percentile(Elapsed, 99) group by time(5m), @Resource.service.version
select count(*) group by if Status >= 500 then 'error' else 'ok'
```

A word like `select`, `where`, `group`, `by`, `time`, `having`, `order` or `limit` is only a keyword where the aggregate syntax expects it, so filters can still name attributes called `select` or `time` (and `select = 1` is a filter on an attribute named `select`). The aggregate names (`count(`, `sum(`, ...) are aggregates wherever a call is written; to name such an attribute, quote it: `` `count` ``.

## Piped queries

```text
[<filter>] | <stage> | <stage> ...
```

A piped query takes the events its filter selects (every event in the time range without one) through stages, in order, each written after a `|`: compute fields, parse text, look values up, join another query's rows, group and aggregate, filter, sort and pick the columns. It returns a table, like an [aggregate query](#aggregate-queries), and runs where one does: the Events page, dashboard panels, `POST /api/query` and `telltail query`. The whole query runs as one query on the store.

```tql
@Level = 'Error' | parse @Message 'took (\d+)ms' as ms | eval n = to_number(ms) | stats avg(n) as avg_ms, count(*) by @Service | where avg_ms > 100 | sort avg_ms desc | limit 10
@Service = 'checkout' | stats count(*) by time(5m), @Level
| eval kb = Bytes / 1024 | where kb > 100 | fields @Timestamp, @Service, kb | sort kb desc | limit 20
| lookup owners on service = @Service | stats count(*) by team | sort count(*) desc
@Level = 'Error' | stats count(*) as n by @Service, time(1h) | stats count(*) as busy_hours by @Service | where busy_hours > 3
@Level = 'Error' | stats count(*) as errors by @Service | join (Kind = 'deploy' | stats count(*) as deploys by @Service) on @Service | where deploys > 0
```

| Stage | Does |
| --- | --- |
| `where <condition>` | Keeps the events (after `stats`, the rows) for which the condition is true |
| `eval <name> = <value>, ...` | Gives each event (or row) a field: a number or text expression, or a property |
| `parse <text> '<regex>' as <name>, ...` | Gives each event a field for each capturing group of a [regular expression](#regular-expressions): the text it picks out of `text` |
| `lookup <table> on <column> = <value> [ci]` | Gives each event the other columns of a [lookup table](/ingest/enrichment#lookup-tables-lookup) as fields: those of the row whose `column` is `value` (ignoring case with `ci`) |
| `join [left\|inner] (<piped query>) [on <column> [= <value>], ...]` | Gives each event (after `stats`, each row) the columns of the row of another query's `stats` whose keys match its values, as fields ([Join](#join)) |
| `stats <aggregate> [as <name>], ... [by <key> [as <name>], ...]` | Groups the events (after another `stats`, its rows): a row for each group, with a column for each key, then for each aggregate |
| `sort <value> [asc\|desc], ...` | Sorts the rows |
| `limit <n>` | Keeps the first `n` rows (1 to 10000) |
| `fields <value> [as <name>], ...` | Makes the result these columns |

Stage names, `as`, `on`, `by`, `asc`, `desc`, `ci`, `left` and `inner` are keywords only where a stage expects them, so attributes can still be called `stats` or `fields`; a `|` in a string or a quoted name (`'a|b'`, `` `a|b` ``) is just a character. The embedded store skips the stored segments a search of `@Message` rules out (`'timeout'`, `@Message search 'card declined'`), in the filter and in a `where` stage before `stats` (any `where` stage, in a query without `stats`) alike: both pick the events. A condition on a field (of `eval`, `parse`, `lookup` or `join`) never rules a segment out, even a field made of `@Message`, and a query with a `join` skips none (its joined query reads events the filter doesn't pick).

### Fields

A field that `eval`, `parse`, `lookup` or `join` gives is named in the stages after it by its name: one word (letters, digits and `_`, not starting with a digit), or anything quoted with backticks (`` eval `kb sent` = Bytes / 1024 ``). Names are case-sensitive, like attributes, and a field hides the attribute of its name (`a.b` is still key `b` of attribute `a`). Defining a field again replaces it from there on, and its definition can use the one it replaces: `eval n = n + 1`. A field is computed where the query uses it, never stored: its definition counts toward the [limits](#limits) each time it is used.

- **`eval`** gives a number or text: any [arithmetic](#arithmetic), [function](#functions) or `if`, or a property (an attribute keeps its JSON value). A condition is an error; make it a value with `if`: `eval slow = if Elapsed > 500 then 'slow' else 'ok'`.
- **`parse`** takes text (a text property or expression) and a regular expression, with the syntax and rules of [`extract()`](#functions), and names a field for each capturing group, in order (one for the whole match when it has none; at most 8 groups, as the embedded store extracts no more: make others non-capturing with `(?:...)`). Each is what `extract()` gives for its group: the text of the first match, `''` when the group took no part in it, null when nothing matches. `parse @Message 'user=(\w+) took (\d+)ms' as user, ms` gives `user` and `ms`; `to_number(ms)` is it as a number.
- **`lookup`** names an uploaded lookup table (quote a name with `-` in it: `` lookup `geo-ip` on ... ``), its key column and the value to look up: a property or expression of each event, looked up by its text. A value that isn't text is looked up as its [`to_text()`](#functions), and prints so: `lookup statuses on code = StatusCode` finds the row keyed `404` for a `StatusCode` of `404` (or `404.0`), and reads back as `lookup statuses on code = to_text(StatusCode)`. The value matches a row when it equals the key exactly (case-sensitive); a key that appears twice matches its first row, and rows with an empty key never match. With `ci` after the value (`lookup owners on service = @Service ci`), case is ignored: both sides are lower-cased by the store as `ci_contains` lower-cases them (`Checkout` finds `checkout`, `İ` finds `i`, `Σ` finds `σ`), and of keys that differ only by case, the first row in the table matches. Each other column becomes a field of its name, holding the matching row's text; with no matching row, or an empty cell, it is null. A query can look up at most 4 tables, of at most 10,000 rows and 1 MB as uploaded, and send at most 256 KB of their rows with it (32 KB a row), counted as sent: URL-encoded, so each quote, bracket, comma, space and non-ASCII byte takes three characters, often three times a table's size as CSV or more (a table looked up twice by the same column counts once). Anyone who can run queries can read a table's rows this way, though only admins can list and download them. A query saved before its table is uploaded (a dashboard panel, say) is checked as far as it can be: the fields of a table not there yet may be any of its columns, so they aren't checked until it runs.

### Stats

`stats` takes the aggregates of an aggregate query's `select` (`count(*)`, `avg(Elapsed)`, `percentile(n, 95)`, ...) and its `group by` keys after `by` (`time(5m)`, properties, expressions), of the events and fields before it, and gives a row for each group, as [group by](#group-by) does. `as` names a column: `stats count(*) as n by @Service as service`.

After `stats`, the stages work on its rows, and can name only its columns: a key or aggregate as written in `stats` (`@Service`, `time(5m)`, `count(*)`), or its `as` name, and fields made of them. A key that is an expression is named only by its `as` name (`by Bytes / 1024 as kb`): its text reads `Bytes`, which isn't a column. `| stats count(*), sum(Bytes) by @Service | where sum(Bytes) > 1000000 | eval avg_bytes = sum(Bytes) / count(*)`. A column that holds an attribute's JSON value compares and sorts as one: numbers by value, text as text. An integer in the 64-bit range sorts exactly, and compares exactly with an integer written as digits, as a property does (see [Values](#values)); compared with another column or an expression, it is a 64-bit floating-point comparison. A key holds the value it groups by, and a whole number stored with a decimal point or exponent (`9007199254740992.0`, `1e3`) groups as the integer it equals: so it compares exactly after `stats`, as an integer, where before it compares as a double (a stored `9007199254740992.0` matches `F = 9007199254740993` before `stats`, but its group doesn't after). A column of `@Level` (a key, or its `first` or `last`) compares with `<`, `<=`, `>` and `>=` by severity, as `@Level` does (`where @Level >= 'Warning'`). `typeof()` of an attribute's column gives the type of the value it holds (a JSON `null` groups with the missing values: null). A `time()` column is a bucket: sort by it or list it, but it isn't compared or computed with (filter `@Timestamp` before `stats`). `lookup`, and a word search (a lone string, such as `'timeout'`), go before the first `stats`.

#### Stats of stats

A query can have up to 4 `stats`. Each after the first groups the rows of the one before, as the first groups events: the average of per-service error counts, or the services whose hourly count was over a threshold in more than three hours.

```tql
@Level = 'Error' | stats count(*) as n by @Service | stats avg(n) as mean, max(n) as worst
@Level = 'Error' | stats count(*) as n by @Service, time(1h) | where n > 100 | stats count(*) as busy_hours by @Service | where busy_hours > 3
| stats count(*) as n by time(1h) | stats max(n) as peak by time(1d)
| stats count(*) as n by @Service | sort n desc | limit 5 | stats sum(n) as top5
```

- **Its aggregates** are `count(*)`, `count(x)`, `count(distinct x)`, `sum`, `avg`, `min`, `max` and `percentile` of the columns before it and expressions of them; an argument may name a column by its text (`max(count(*))`). `first()` and `last()` take events in time order, which the rows of `stats` have none of.
- **Its keys** are columns, or expressions of them (named with `as` to name them after it). A key keeps its column's type: an attribute's JSON value groups and compares as one, and a column of `@Level` still compares by severity. `time(w)` buckets the time column of the `stats` before again, `w` a whole number of its buckets (`time(1h)` then `time(1d)`, not `time(90m)`); it needs one (the `stats` before grouped by `time(...)`).
- **After it**, only its columns can be named (and fields made of them), and the last `stats` makes the result's columns. A `time()` key, or a key of the time column before, charts as a bucket of its width.
- **A column named by its text** (`sum(Bytes)`, kept as a key from a `stats` before) means what its names meant where it was written. If one of those names is another column or field by then (an `eval Bytes = ...` or `as Bytes` in between), it can't be named by its text: name it with `as` where it's written (`sum(Bytes) as bytes`).
- **`where`, `sort` and `limit`** after a `stats` work on its rows, up to the next `stats`. A `limit` there keeps the first rows in that `sort` order (then the default one, as [results](#results) order them, so rows that sort the same are the same on every store) for the next `stats` to group; a `sort` there without a `limit` changes nothing. A `stats` over no rows (all filtered out) without keys gives one row, as an aggregate query does.

### Join

```text
| join [left|inner] (<piped query>) [on <column> [= <value>], ...]
```

`join` runs another piped query over the same events and gives each event (after `stats`, each row) the columns of its row that matches, as fields: deploys per service beside errors per service, each service's share of the total, or each hour's errors out of all its events.

```tql
@Level = 'Error' | stats count(*) as errors by @Service | join (Kind = 'deploy' | stats count(*) as deploys by @Service) on @Service | eval per_deploy = errors / deploys
| stats count(*) as n by @Service | join (| stats count(*) as total) | eval share = n / total | sort share desc
@Level = 'Error' | stats count(*) as errors by time(1h) | join inner (| stats count(*) as all by time(1h)) on time(1h) | eval rate = errors / all
@Level = 'Error' | join (| stats count(*) as calls by @Service as svc) on svc = @Service | where calls > 1000 | fields @Timestamp, @Service, @Message, calls
```

- **The joined query** is a piped query in parentheses, with its own filter and stages: `where`, `eval`, `parse`, `stats`, `sort`, `limit` and `fields` (no `lookup` or `join`), and at least one `stats`: `join` matches rows to the groups of its last one. It names the events' properties and its own fields, never the fields of the query it is in; computed fields and dashboard variables work in it. It reads the same events: the time range, and the signals, ad-hoc filters and [access policies](/operations/access-policies) a query runs with narrow both alike. Its terms and attribute reads count toward the whole query's [limits](#limits).
- **`on`** lists every key of the joined query's last `stats` once, by its column's name there (`@Service`, `time(1h)`, an `as` name), so at most one of its rows matches each row. `on k` matches its `k` with the rows' own `k`; `on k = <value>` with a value of each row: a property, field or column, or an expression of them (not a constant). They match when their texts are equal, case-sensitive (a value that isn't text matches by its [`to_text()`](#functions), and prints so: `on code = to_text(StatusCode)`); null matches nothing. Groups whose keys have the same text (the number `1` and the text `'1'` of a key that holds both) join as one: one of them, so a row never matches more than one. A `time()` key matches only a time, `@Timestamp` or a `time()` column, at the same instant. Without keys (a `stats` with no `by`), `join` takes no `on`: its one row joins every row.
- **Its other columns** become fields of their names and types (a JSON value stays one; a number joined after a `stats` charts as an aggregate). Each needs a plain name (a word, or quoted with backticks): name `count(*)` with `as` to join it. A matched key's column under a name that can't be a field (`@Service` beside `svc`, when `on` matches `svc`), or listed in `fields` without `as` (`team` in `fields team as t, team`), is left out: the rows have its value already. Name it with `as` to join it. A field hides the attribute of its name, as `eval` does, but a name the rows already have (a field, or a column of `stats`) is an error: name the joined column otherwise with `as`. A time column joins as a time; one of `time()` buckets keeps their width, so a later `stats` can group by it (and bucket it again by a whole number of them).
- **`left`** (the default) keeps the rows no row matches, their joined fields null; **`inner`** leaves them out.
- **Where it goes**: before or after a `stats` (after it, `join` matches its rows), not after a `limit`; at most 2 in a query. A joined query may give at most 100,000 rows: one more makes the query fail (`400`) rather than join only some, so filter it or group by fewer keys. A `limit` in it keeps its first rows in its order, as at the end of a query. A query with a `join` is never read from a [rollup](/features/rollups).

### Order and columns

The first `stats` can't follow `sort` or `limit`, and `where`, `sort` and `join` can't follow `limit` (until the next `stats`). Only the last `sort` counts, and of two `limit`s the smaller; after a `stats`, these are each of its own rows (see [Stats of stats](#stats-of-stats)).

- **Without `stats`**, there is a row for each event: its `@Timestamp`, `@Level` and `@Message`, then each field in the order it was first given. Rows are the newest events first, unless sorted; events that sort the same are newest first.
- **With `stats`**, the last one's columns, then each field given after it. Rows are in the order of an aggregate query's [results](#results) unless sorted (which breaks ties).
- **`fields`** makes the result its columns, in order: a property, a field, a column of `stats` (after it), or an expression, named by `as` or as written (`count(*)`, `` `kb sent` ``). Fields named with `as` can be used after it. A name may not appear twice.

Column types are those of [results](#results), and `@Timestamp` is a `time`, `@Id` a `string`. A `stats` column named by `as` charts as what it is: a count's empty buckets are 0, and a `time()` bucket keeps its width (`POST /api/query` gives its text as `of`). A result with a `time()` key charts on the Events page; any other is a table. Without a `limit`, `POST /api/query` returns at most 1000 rows (its own `limit` can ask for more).

### Where they don't run

A piped query returns rows, not events, so it is an error (saying so) wherever a filter is expected: Live mode, signals, ingest filters and the like. Alert rules take a filter or a `select` query, not a piped one. Its rows don't open the events they count: there is no [drilldown](/features/dashboards-alerts#drilldowns) for them.

## Metric queries

```text
metric <function>(<metric name>[, <percentile>]) [where <filter>] [group by <key>, ...]
```

A metric query aggregates one metric's [data points](/ingest/otlp#how-otlp-maps-to-metrics) over the time range: one number per group. Its result has the shape of an [aggregate query](#aggregate-queries)'s (the group columns, then the value, named like `rate(http.server.requests)`), so it charts on a dashboard, runs on `POST /api/query` and drives alert rules. The [metrics explorer](/features/metrics) writes them for you.

```tql
metric rate(http.server.requests) group by time(1m), @Service
metric increase(http.server.requests) where `http.route` = '/pay' and @Environment = 'prod'
metric percentile(http.server.request.duration, 95) group by time(5m)
metric last(process.memory.usage) group by @Resource.host.name
metric avg('queue-depth') where @Service = 'worker'
```

The metric name is written as it was sent: dot-separated plain names bare, anything else quoted (`'queue-depth'`).

### Functions

| Function | Gauges | Sums | Histograms |
| --- | --- | --- | --- |
| `avg` | Average value | Average value | Average observation: sum ÷ count recorded in the range |
| `min`, `max` | Smallest, largest value | Smallest, largest value | Smallest, largest observation (from the points' min and max, over each point's whole period) |
| `sum` | Sum of values | Sum of values | Sum of the observations recorded in the range |
| `count` | Data points | Data points | Observations recorded in the range |
| `last` | Each series' latest value, added up over the group's series | Same | — |
| `increase` | — | How much the sum grew | Observations recorded (as `count`) |
| `rate` | — | `increase` per second | Observations per second |
| `percentile(m, n)` | — | — | The n-th percentile (0 to 100) of the observations recorded in the range, estimated from the buckets |

A function that doesn't apply to the metric's type is an error that lists the ones that do. A series is one combination of name, type, temporality, whether monotonic, scope, resource and attributes.

**Increases.** Delta points each count in full. Cumulative points count as the difference from the same series' previous point. For a series' first point in the range, that is its last point in the 10 minutes before the range (read as a baseline, never counted itself), so a 5 minute window over a counter exported every minute counts all 5 minutes. A series that exported nothing in those 10 minutes has no baseline: if its start time is in the range or those 10 minutes (it started there, from zero) and before the point's time, its first point counts in full, so an SDK series that starts inside a window adds its first export in full; otherwise (it started earlier, or its start time is unknown) that point only sets the baseline, and the growth before it is missed. A new start time, or a monotonic sum (or a histogram's count) going down, is a reset: the point counts from zero. A point whose start time equals its time is a reset with unknown start: a baseline only, never counted, wherever it is (the series' first point, or after a baseline). A start time after the point's time is invalid: ingest stores it as unknown (as when not given), so the series counts as differences. A query without a `from` (`POST /api/query` with none) reads no baseline: every series' first point is then a baseline only. A series' points with the same time are taken in the order they were stored, and those stored together too in order of start time, then value (a histogram's count, sum, bounds, then bucket counts; lists element by element), smaller first, as a counter's would be; `last` likewise takes the latest by time, ingest, then start time, then the larger value (NaN counts as larger than any number, as in the order above). `rate` divides each `time()` bucket's increase by the bucket's width, or without `time()` by the query's time range (no value without one).

**Percentiles** add up the buckets' increases per bounds and interpolate linearly within the bucket the percentile falls in, bounded by the observed min and max when known; series with different bounds are merged onto all of their bounds, which is approximate.

### where and group by

`where` is a filter over data points: `@Timestamp`, `@Service`, `@Environment`, `@Name`, `@Resource.<key>`, the data point's attributes, with every operator and function of [filters](#comparisons). Event and span built-ins (`@Level`, `@Duration`, ...) and [computed fields](#computed-fields) are errors here. `group by` takes `time(<width>)`, the same built-ins, attributes and expressions as an aggregate query's (at most one `time()`).

Rows are ordered by time bucket, then the other keys; there is no `having`, `order by` or `limit` (the request's row cap still applies, marking the result `truncated`). Without `group by` the result is one row, or none when the metric has no data points in the range.

`metric` is only a keyword when followed by a function call (`metric rate(`), so `metric = 1` is still a filter on an attribute named `metric`.

## Limits

| Limit | Value |
| --- | --- |
| Query length | 4096 characters |
| Nesting of parentheses, `not`, `if`, function calls and a leading `-` | 64 levels |
| Nesting of arithmetic, `if`, functions and their conditions (`a + b + c` is two levels; a `not`, or an `and` inside an `or`, is one more) | 64 levels |
| Aggregates in one `select` | 16 |
| `group by` keys | 8 |
| `order by` keys | 8 |
| `limit` | 1 to 10000 |
| `time()` bucket width | 1s to 366d |
| `now()` offset | 36525 days either way |
| Values in one `in [...]` list | 256 |
| Values of one dashboard variable (a query is given) | 100 |
| Computed field definition | 1000 characters |
| Computed fields | 100 |
| Computed field definitions one query's references add (each reference counts its definition's length) | 4096 characters |
| `[?]` and `[*]` in one property path | 4 |
| Terms of a piped query as it runs (each field counted at each use) | 10000 |
| Attribute reads of a piped query as it runs (each field counted at each use) | 512 |
| Columns of a piped query | 64 |
| Capturing groups of a `parse` stage's regular expression | 8 |
| `stats` stages in one query | 4 |
| `lookup` stages in one query | 4 |
| `join` stages in one query | 2 |
| Rows of a joined query (more fail the query) | 100000 |
| Rows of a table a query looks up | 10000 |
| Size of a table a query looks up (as uploaded) | 1 MB |
| Lookup table rows one query sends | 256 KB |
| `matches` repeat count `{n,m}` (and nested repeats, multiplied) | 1000 |
| Terms in one `search` | 16 |
| Events per page (`GET /api/events` `limit`) | default 100, max 1000 |
| Aggregate rows (`POST /api/query` `limit`) | default the query's `limit`, else 1000; max 10000 |
| Traces per list (`GET /api/traces` `limit`) | default 100, max 1000 |
| Services or operations per list (`GET /api/traces/services` `limit`) | default and max 1000 |
| Spans per trace | 10000 |
| Service map nodes and edges (`GET /api/traces/service-map`) | 1000 busiest each (plus the other ends of the kept edges as nodes) |

The server can lower these and add a timeout and a maximum time range with the `Query:*` [settings](/reference/configuration#query).

## Errors

An invalid query is a `400` whose message says what is wrong and whose `position` and `length` (offsets into the query text, as in JavaScript strings) say where; the editor underlines that range. For `1 < Elapsed < 5`:

```json
{"title":"Invalid filter","status":400,"errors":{"filter":["Comparisons can't be chained; join them with and/or."]},"position":12,"length":1}
```
