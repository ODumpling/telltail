# Error groups

The same exception thrown a thousand times is one problem, not a thousand. TellTail gives every event with an exception, and every span with status `Error`, an **error group**: a fingerprint shared by the occurrences of one error. The **Errors** page lists the groups with how often each occurred, its trend, when it was first and last seen, which services it came from and its latest occurrence. Mark a group **resolved** or **ignored**; if a resolved group occurs again it comes back as **regressed**.

## How events are grouped

The fingerprint is worked out when an event or span is ingested, by every ingest path, and stored with it (the `@ErrorGroup` built-in, 16 lowercase hex characters).

- **Events with an exception** group by the exception's type and its **top five stack frames**, normalised so that what changes between occurrences of the same error doesn't split it. Line numbers, file paths, memory addresses and generated names are left out: async state machines, lambdas and closures, anonymous classes, numbered Go closures, classes and methods generated at run time (Java proxies such as `$Proxy12` and `jdk.proxy2`, Hibernate and CGLIB proxies, generated reflection accessors, `$$Lambda` classes, .NET's `lambda_method12`), and bundle hashes in JavaScript file names (`app.3f9a1c2b.js`, `index-BkS3c_9x.js`). So are runtime frames that sit above the code that threw (.NET's exception rethrow and task machinery, Go's `runtime` frames, Node's `node:internal` frames). Stack traces from .NET, Java (and other JVM languages), Python (including 3.11 exception groups), JavaScript (V8 and Firefox formats) and Go (with or without argument lists) are understood; the type comes from the exception text, or from an `exception.type` attribute (OpenTelemetry logs).
- **An error thrown inside a library**, where none of the top five frames is your own code (a database driver, an HTTP client, the runtime), also groups by the **first one or two frames of your code** below them. A connection timeout in the orders query and the same timeout in the billing query are two groups, and the group's page shows your frame as where it was thrown. Library code is: for .NET, frames without a source file or with a package (`/_/`) path, or when no frame has a file, well-known namespaces (`System.`, `Microsoft.`, `Npgsql.`, ...); for Java, the JDK and well-known library packages (`java.`, `jakarta.`, `kotlin.`, `org.springframework.`, `org.hibernate.`, `org.apache.`, ...); for Python, `site-packages`, `dist-packages` and the standard library; for JavaScript, `node_modules`, `node:` and frames outside script files; for Go, the standard library (package paths without a dot), so every module path with a domain (`github.com/...`, including third-party modules) counts as your code.
- **Chained exceptions** group by their **root cause**: Java's last `Caused by:`, .NET's innermost `--->` inner exception, and in Python the original exception of a `raise ... from` chain. Two different errors wrapped by the same framework exception (a Spring `NestedServletException`, a `TargetInvocationException`) are two groups.
- An exception **without frames** we can read groups by its type and its message, with numbers, quoted text, GUIDs, hex values, email addresses, file paths, the paths of URLs, JWTs and the generated part of Kubernetes pod names (`payments-7d9f8c6b5-x2k4p` reads `payments-<pod>`) masked: `Order 17 has no lines` and `Order 42 has no lines` are one group.
- **Spans with status `Error`** group by service, span name and exception type (from the span's `exception` event, if it has one). Only numbers, GUIDs and long hex values in a span name are masked (`GET /users/123` and `GET /users/456` are one group); its paths aren't, since span names are meant to name an operation (`GET /api/users/{id}`), so `GET /api/users/{id}` and `GET /api/orders/{id}` are two groups. The same exception thrown by two services, or in two operations, is two groups. A span whose status isn't `Error` has no group, even with an `exception` event.

The event's service is not part of an exception's fingerprint: an exception thrown by shared code in several services is one group, whose **Services** lists them all.

Grouping starts when you upgrade to a version with it: events and spans stored before then have no `@ErrorGroup` and don't appear on the Errors page. The fingerprint has a version of its own; if a future version changes how it is worked out, the change notes will say so. If working out a fingerprint ever fails, the event or span is stored without a group rather than refused, counted by the `telltail.ingest.fingerprint.failed` metric (tagged `signal`: `logs` or `traces`) and logged at most once a minute.

## The Errors page

**Errors** in the sidebar lists the groups with occurrences in the time range (the last 24 hours by default), most recently seen first; sort by **Count** or **First seen** instead. Each row shows the error's title (the type and the first line of the first occurrence's message, normalised as a frameless message is, so `Order <n> has no lines`), where it was thrown (the top frame, or the span name with its numbers and ids masked), a trend over the range, the count, the services and when it was last and first seen. Search by text in the title, type, top frame or fingerprint, or narrow to a service. Search matches the normalised title, so a literal id or number in a message won't match (`Order 42` finds nothing; `Order <n>` or `has no lines` finds the group).

The tabs choose by status: **Unresolved** (the default, including regressed groups and ignores whose time is up), **Resolved**, **Ignored** and **All**, each with how many groups in the range have it.

Open a group for its trend in detail, its counts, the latest event with its stack trace (or, for a span error, the latest span), and links to **all its events** (the Events page filtered with `@ErrorGroup = '<fingerprint>'`) or **traces with it** (the same filter on the Traces page).

The list reads at most the 1000 most recently seen groups in the range; when there were more it says so, and a shorter range shows the rest.

A user whose [access policies](/operations/access-policies) filter rows sees only the groups with occurrences they may read, counted from those in the range (first seen too), and each titled from the newest of them (search matches that title and the fingerprint; a list reads at most 10 traces for the titles of groups of spans, spent on the groups it would show first, and the rest read `Error group <fingerprint>`). A group's status is shared: they see it as everyone does, and an Editor among them changes it only for a group with an occurrence they may read within `Query:MaxRange`. An event's link to its group opens on the day around it.

## Resolve and ignore

Editors and Admins change a group's status, from the list or the group's page; Viewers see it. Each change is in the [audit log](/operations/security#audit-log) (`error_group.status`, naming the group by type and fingerprint, never its message).

- **Resolve** once a fix is out. A resolved group leaves the Unresolved tab. If it occurs again, **after** you resolved it (by the occurrence's own time, so events from before the fix arriving late don't count), it is **regressed**: unresolved again, marked as such, with the time it came back.
- **Ignore** for an hour, a day, a week or until reopened: the group leaves the Unresolved tab and new occurrences don't change that. When the time is up it is unresolved again.
- **Reopen** a resolved or ignored group to make it unresolved.

Statuses and titles are kept in the metadata database, so they survive [retention](/operations/retention) of the events themselves (a group with no occurrences in the range still opens from a link), and are in [backups](/operations/backup) and [migrations](/operations/migration) to PostgreSQL. That is why a title, and a span group's span name, is normalised: the numbers, ids, email addresses, paths and tokens in a message aren't kept past retention.

## Alerts on errors

### New or regressed groups

An [alert rule](/features/dashboards-alerts#new-or-regressed-error-groups) of the kind **New or regressed error groups** tells you when an error you haven't seen before appears, or a resolved one comes back:

- Each **new** group fires once, when its row is made (on its first occurrence), and each **regression** fires once, when a resolved group occurs again after its resolve.
- **Ignored** groups never fire (a new group ignored before the rule next runs doesn't either), and **resolved** groups fire only when they regress.
- Optionally narrowed to a **service** and an **environment**: only groups with occurrences from them count.
- One notification per check lists the groups found (at most 50, with how many in all), each with a link to its page when `Alerts:PublicUrl` is set.

The rule checks on its interval and reads the groups that became new or regressed up to 2 minutes before the check, so a group recorded just then is read by the next check rather than missed. A group's times are taken by the node that records it, so with several nodes their clocks must agree to well within that (keep them synchronised with NTP). There is no reminder or resolve notification: the rule is firing after a check that found groups and OK after one that found none.

### Counts by group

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

A query rule on `@ErrorGroup` counts occurrences; it doesn't know a group's status. It keeps firing for a group you have resolved or ignored while the occurrences go on, and it can't tell a new group from an old one. For those, use a **New or regressed error groups** rule.

## Storage

The fingerprint is a column of the events and spans tables in both [storage](/operations/scaling) backends, so `@ErrorGroup` filters and grouping cost about what `@Service` does. The embedded store records which segment files have the column: older files are read as having none. ClickHouse adds the column (with a bloom filter index) when the server starts.

API: `/api/errors` (see the [API reference](/reference/api#error-groups)).
