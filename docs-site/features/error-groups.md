# Error groups

The same exception thrown a thousand times is one problem, not a thousand. TellTail gives every event with an exception, and every span with status `Error`, an **error group**: a fingerprint shared by the occurrences of one error. The **Errors** page lists the groups with how often each occurred, its trend, when it was first and last seen, which services it came from and its latest occurrence. Mark a group **resolved** or **ignored**; if a resolved group occurs again it comes back as **regressed**.

## How events are grouped

The fingerprint is worked out when an event or span is ingested, by every ingest path, and stored with it (the `@ErrorGroup` built-in, 16 lowercase hex characters).

- **Events with an exception** group by the exception's type and its **top five stack frames**, normalised so that what changes between occurrences of the same error doesn't split it. Line numbers, file paths, memory addresses and generated names (async state machines, lambdas and closures, anonymous and proxy classes, numbered Go closures, bundle hashes in JavaScript file names) are left out, as are runtime frames that sit above the code that threw (.NET's exception rethrow and task machinery, Go's `runtime` frames, Node's `node:internal` frames). Stack traces from .NET, Java (and other JVM languages), Python, JavaScript (V8 and Firefox formats) and Go are understood; the type comes from the exception text, or from an `exception.type` attribute (OpenTelemetry logs).
- An exception **without frames** we can read groups by its type and its message, with numbers, quoted text, GUIDs and hex values in the message masked: `Order 17 has no lines` and `Order 42 has no lines` are one group.
- **Spans with status `Error`** group by service, span name and exception type (from the span's `exception` event, if it has one). The same exception thrown by two services, or in two operations, is two groups. A span whose status isn't `Error` has no group, even with an `exception` event.

The event's service is not part of an exception's fingerprint: an exception thrown by shared code in several services is one group, whose **Services** lists them all.

Grouping starts when you upgrade to a version with it: events and spans stored before then have no `@ErrorGroup` and don't appear on the Errors page. The fingerprint has a version of its own; if a future version changes how it is worked out, the change notes will say so.

## The Errors page

**Errors** in the sidebar lists the groups with occurrences in the time range (the last 24 hours by default), most recently seen first; sort by **Count** or **First seen** instead. Each row shows the error's title (the first line of the first occurrence), where it was thrown (the top frame, or the span name), a trend over the range, the count, the services and when it was last and first seen. Search by text in the title, type, top frame or fingerprint, or narrow to a service.

The tabs choose by status: **Unresolved** (the default, including regressed groups and ignores whose time is up), **Resolved**, **Ignored** and **All**, each with how many groups in the range have it.

Open a group for its trend in detail, its counts, the latest event with its stack trace (or, for a span error, the latest span), and links to **all its events** (the Events page filtered with `@ErrorGroup = '<fingerprint>'`) or **traces with it** (the same filter on the Traces page).

The list reads at most the 1000 most recently seen groups in the range; when there were more it says so, and a shorter range shows the rest.

## Resolve and ignore

Editors and Admins change a group's status, from the list or the group's page; Viewers see it. Each change is in the [audit log](/operations/security#audit-log) (`error_group.status`, naming the group by type and fingerprint, never its message).

- **Resolve** once a fix is out. A resolved group leaves the Unresolved tab. If it occurs again, **after** you resolved it (by the occurrence's own time, so events from before the fix arriving late don't count), it is **regressed**: unresolved again, marked as such, with the time it came back.
- **Ignore** for an hour, a day, a week or until reopened: the group leaves the Unresolved tab and new occurrences don't change that. When the time is up it is unresolved again.
- **Reopen** a resolved or ignored group to make it unresolved.

Statuses and titles are kept in the metadata database, so they survive [retention](/operations/retention) of the events themselves (a group with no occurrences in the range still opens from a link), and are in [backups](/operations/backup) and [migrations](/operations/migration) to PostgreSQL.

## Alerts on errors

`@ErrorGroup` is a TQL built-in for events and spans, so it works anywhere a filter does: [signals](/features/live-tail-signals), live tail, dashboards and [alert rules](/features/dashboards-alerts). Every group by its count, as a dashboard table:

```tql
select count(*) where has(@ErrorGroup) group by @ErrorGroup order by count(*) desc
```

An alert rule per group, with the threshold `> 50`, fires for each group with more than 50 occurrences in its window:

```tql
select count(*) where has(@ErrorGroup) group by @ErrorGroup
```

Or one group you are watching after a fix:

```tql
@ErrorGroup = '3fa9c2d41b7e8a05'
```

A grouped alert rule fires once per group, and its notifications name the group's fingerprint: open `/errors/<fingerprint>` for the group.

## Storage

The fingerprint is a column of the events and spans tables in both [storage](/operations/scaling) backends, so `@ErrorGroup` filters and grouping cost about what `@Service` does. The embedded store records which segment files have the column: older files are read as having none. ClickHouse adds the column (with a bloom filter index) when the server starts.

API: `/api/errors` (see the [API reference](/reference/api#error-groups)).
