# Computed fields

A computed field is a named value worked out from each event when a query reads it: the user name in `login ok user=alice`, the order number in `order 1042 placed`, a size in kilobytes, or a status bucket. Define it once in **Settings › Computed fields**, then use it as `$name` anywhere a property goes in a query.

```tql
$user = 'alice'
$order_id = '1042'
$kb > 512 and $route like '/api/%'
select count(*), avg($kb) group by $user
select count(*) group by $outcome
```

Nothing is stored per event: the stores work the field out as the query runs (live tail in memory), so a new field works on events ingested long before it existed, and changing one changes every query that uses it.

## Defining one

Each field has a **name** (letters, digits and `_`, not starting with a digit, up to 64 characters; names ignore case, so `$User` is `$user`), an optional description, and one of two kinds:

- **Regular expression**: a text property to read (usually `@Message`) and a [regular expression](/query/reference#regular-expressions). The field is the text of the first capturing group `(...)` of the first match, or the whole match when the pattern has no group; it has no value when the pattern doesn't match. `user=(\w+)` on `@Message` gives `alice` for `login ok user=alice`.
- **Expression**: a TQL [property](/query/reference#properties) or a number or text expression of an event's properties, such as `Http.Route`, `Bytes / 1024`, `if StatusCode >= 500 then 'error' else 'ok'` or `lower(extract(@Message, 'user=(\w+)'))`.

The docs' examples use these fields:

| Field | Kind | Definition |
| --- | --- | --- |
| `$user` | Regular expression | `user=(\w+)` on `@Message` |
| `$order_id` | Regular expression | `order (\d+)` on `@Message` |
| `$kb` | Expression | `Bytes / 1024` |
| `$route` | Expression | `Http.Route` |
| `$outcome` | Expression | `if StatusCode >= 500 then 'error' else 'ok'` |

A regular expression field is the expression `extract(source, 'pattern')` (see [`extract()`](/query/reference#functions)), so the two kinds behave alike. Errors point at the part of the pattern or expression that is wrong.

Viewers see the fields (the query box suggests them, and event details show their values); Editors and Admins create, edit and delete them. Changes are recorded in the [audit log](/operations/security#audit-log).

## Using one

- **A field defined as a property** (`Http.Route`) is that property: it compares, matches and groups exactly as the property does.
- **A field defined as an expression** is a number or text. Comparing it with a value of the other type is an error. When it has no value (a pattern that doesn't match, a missing property), a comparison with it is false, so `!=` is true, and `$user = null` or `not has($user)` finds those events.
- It works in searches, aggregates and `group by` (the column is named `$user`), live tail, [signals](/features/live-tail-signals#signals), [dashboards and alert rules](/features/dashboards-alerts).
- **Event details** list every field's value for the event, under **Computed**.
- It can't be used in span filters, [ingest filters](/ingest/filters), [event forwarding](/operations/forwarding) or [retention rules](/operations/retention): those decide what is dropped, sent or deleted, and a definition edited later would quietly change that. A definition can't use another computed field.

An unknown `$name` is an error that lists the fields there are.

## Changing and deleting

What uses a field reads its definition every time it runs. So that an edit can't silently break them, a field that **signals, alert rules or dashboard panels** use:

- can't be deleted or renamed (changing only the case of its name is fine);
- can't be redefined so that any of them stops being a valid query (for example, from text to a number while a signal compares it with text).

The refusal names what uses it; change those first. Saved workspace queries and query history aren't checked: like any query, one that names a field that no longer exists fails with an error saying so.

## Limits

| Limit | Value |
| --- | --- |
| Computed fields | 100 |
| A definition | 1000 characters |
| Definitions one query's references add (each reference counts its definition's length) | 4096 characters |

A query's references are written out into what the store runs, so a field with a long definition used many times can reach the last limit.
