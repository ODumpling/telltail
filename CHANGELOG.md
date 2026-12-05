# Changelog

Notable changes, newest first. Breaking changes are marked **Breaking**.

## Unreleased

### Added

- **Workspaces:** a workspace holds a selection of signals, dashboards and saved queries. Choose one in the sidebar's switcher and the Events page's signals sidebar and the Dashboards page list only its signals and dashboards (selected signals stay listed); its saved queries appear under the signals and run on the Events or Traces page. **Save query** on those pages adds the current query to the workspace, and a signal or dashboard created in a workspace joins it. Shared workspaces are seen by everyone and managed by Editors; personal ones are seen and managed only by their owner (Viewers too). Each user can pick a default workspace to start in; switching applies to the browser. Changes are audit-logged (counts only, not the queries). The new **Workspaces** page lists them. API: `/api/workspaces`.
- TQL aggregate queries take `having`, `order by` and `limit`, so "the 10 slowest routes" is `select avg(Elapsed) group by \`http.route\` order by avg(Elapsed) desc limit 10`. `having` keeps the groups whose aggregates pass a condition (`having count(*) > 100`). `order by` sorts by group keys, aggregates or expressions of them, `asc` or `desc`. New aggregates `first(p)` and `last(p)` give a property's value in the earliest and latest event. Charts on the Events page and dashboards keep the query's order, and show time buckets that `having` or `limit` left out as gaps, not 0. Infinite aggregates (shown as null) now sort last with the nulls, also in the default order. `first()` and `last()` of a number expression work in `having` and `order by` expressions like any aggregate. `POST /api/query` returns the query's `limit` rows by default, and a result cut by it isn't marked `truncated`. Alert rules don't take these clauses or `first()`/`last()`. This works on every storage backend.
- Helm chart: releases publish it to `oci://ghcr.io/odumpling/charts/telltail` and attach it to the GitHub release. New values: `autoscaling` (a HorizontalPodAutoscaler in scaled mode), `podDisruptionBudget` (scaled mode, on by default: at most one pod down at a time) and `otlpGrpcIngress` (OTLP/gRPC through an Ingress).
- `Auth:RequireHttps=true` takes UI and API requests over HTTPS only: plain HTTP is redirected (or refused when no HTTPS port is known), HTTPS responses send HSTS, and sign-in cookies are always `Secure`. Ingest and health probes stay on plain HTTP.
- TQL array matching: `Tags[?] = 'beta'` matches an event when any element of `Tags` does, `Items[*].Qty > 0` when every element does (an empty array too), and `Items[0].Sku` reads one element. They nest (`Orders[?].Items[?].Sku = 'A-100'`) and work with every condition (`in`, text matching, `has()`, `starts_with()`, ...), on every storage backend and in live tail. `length(Tags)` counts an array's elements.
- TQL functions: `starts_with`, `ends_with`, `lower`, `upper`, `length`, `substring` and `index_of` on text (counted in code points); `hour_of_day(@Timestamp)` and `day_of_week(@Timestamp)` (UTC); `typeof(attribute)` (`'string'`, `'number'`, ... or null when missing); and `now()` with relative times, `@Timestamp > now() - 1h`. They work in filters, `if`, aggregates and `group by` (`select count(*) group by hour_of_day(@Timestamp)`), on every storage backend and in live tail, which upper- and lower-cases text as the store does.
- **Query history:** the query box on the Events and Traces pages remembers the queries you run. Press <kbd>↑</kbd>/<kbd>↓</kbd> in the box to step through them, or pick one from the clock menu to run it again; **Clear history** deletes them. History is per user (shared while sign-in is off) and keeps your 50 most recent event filters, aggregate queries and trace filters. API: `GET`/`POST`/`DELETE /api/query-history`.
- TQL arithmetic (`+ - * / %` on numbers, null on missing or non-numeric operands and on division by zero), comparisons of two properties or expressions (`Retries > MaxRetries`, `Bytes / 1024 > 10`) and `if <condition> then <a> else <b>`. Aggregates and `group by` take expressions: `select sum(if @Level = 'Error' then 1 else 0) group by Bytes / 1024`. Live tail matches the same events.
- **Surrounding events:** **Show context** in the event details opens the events just before and after an event by timestamp, ignoring the search filter. The event is highlighted, more can be loaded on either side, and the list can be narrowed to the same service, resource or trace. API: `GET /api/events/{id}/context`.

### Changed

- **Breaking:** ClickHouse 24.3 or later is required: every read sets `max_parser_backtracks`, which older servers reject. Upgrade ClickHouse before deploying this release.
- TQL compares an integer beyond 2^53, written as digits, exactly with a stored integer: `n = 9007199254740993` no longer also matches `9007199254740992`, on every storage backend and in live tail. A number written with a decimal point or exponent (`9.007199254740993e15`), and comparisons of two properties or expressions, still use 64-bit floating point.
- **Breaking:** the ingest counters `telltail.ingest.events.committed` and `telltail.ingest.events.failed` are now `telltail.ingest.records.committed` and `telltail.ingest.records.failed`. They count log events and spans (split by the `signal` tag, `logs` or `traces`), so the old names were misleading. Update dashboards and alerts that use them.
- CLEF `@t` and JSON `timestamp` accept ISO 8601 only. Values with extra text, such as `2026-12-03 Thursday`, are rejected.
- OTLP/JSON trace and span ids must be hex. A base64 id is rejected with `400`. A log record or span link whose ids are the wrong length (trace ids are 16 bytes, span ids 8) is rejected.
- A JSON number beyond the 64-bit floating-point range is stored as the largest finite number of its sign on every storage backend. Before, the embedded store kept it as infinity and ClickHouse clamped it.
- A whole number written as a floating-point number of 2^53 or more in size, inside the 64-bit integer range (such as `1.2e17`), is stored as its exact integer, so ClickHouse and the embedded store read the same value.
- `group by` and `count(distinct ...)` treat equal numbers as one value: `1`, `1.0` and `1e0` form one group, with the same key on every storage backend.
- The trace list summarizes a span that was sent more than once from its first stored copy, like the trace view.
- A span repeated within one OTLP request is stored once.
- Redaction rules also apply to resource attributes, and to the service and environment taken from them.
- The embedded store takes a lock file (`store.lock`) in its data folder and refuses to open a folder another server or command already uses. Run one server per data folder, on a file system with working file locks (not some NFS or SMB shares).
- Retention skips its passes while a cutover to ClickHouse runs, and runs one pass at a time across nodes in scaled mode, manual runs included.
- The last retention run and `POST /api/retention/run` count deleted spans apart from events (`spansDeleted`); a skipped pass is marked `paused`.
- Settings › Storage and `GET /api/storage` show span segments and hot spans apart from events (`spans`).
- Saving a dashboard that someone else saved since you started editing it is refused (`409`) instead of overwriting their changes. Dashboards carry a `version`; API clients can send it back with `PUT /api/dashboards/{id}` to get the same check.
- Clicking a dashboard panel's chart, table or value opens its query in Events, like its title.
- The Signals sidebar stops at 50 selected signals, the most one search combines, and says so.
- New user names are limited to 256 characters (the column's length; SQLite didn't enforce it). Existing longer names keep working, and `migrate metadata` names them instead of failing partway.

### Fixed

- On ClickHouse, a TQL path through an object or array that also holds a whole number of 2^64 to 1e21 in size (such as `1e20`, or below −2^63) now finds its value: `Items[1] = 'x'` matches `{"Items":[1e20,"x"]}`, and `Items[?]`, `Items[*]`, `length()` and `typeof()` read such arrays too. Before, the whole object or array read as missing. Grouping and counting by such objects and arrays (`count(Items)`, `group by Items`) count them too; before, they read as null. Nested `[*]` (`Matrix[*][*] > 0`) also matches correctly on servers run with `allow_experimental_analyzer = 0`.
- On ClickHouse, a retention of more days than have passed since 1970 (up to the 36,500-day maximum) no longer deletes every event or span. Before, a retention pass dropped all daily partitions, and with more than about 28,900 days the table TTL expired current rows. Rows timestamped from 2106-02-07 to 2149-06-06 are no longer expired at once under any retention. The first retention pass after the upgrade changes each table's TTL (it recalculates expiries only). In scaled mode, a node still on the old version sets the old TTL back when it runs a pass, so upgrade every node before relying on a long retention.
- On ClickHouse, a time filter or range reaching before 1970 or past 2149-06-06 (such as `@Timestamp > now() - 36525d`, `@Timestamp > '1950-01-01'` or a range from 1950) no longer misses every event.
- Windows: `uninstall.ps1 -RemoveData` deletes only TellTail's own files from the data folder, keeping other files there (and the folder with them). A relative `Storage__DataPath` in the service's registry settings resolves against the app folder in both scripts, as the service resolves it, and the uninstaller never deletes a data folder inside the app folder unless asked.
- With `Kestrel:Endpoints` configured, OTLP/gRPC ingest is served on `Ingest:OtlpGrpcUrl` as one more endpoint; before, it was silently not served. A configured endpoint on the same port fails startup with a clear message.
- Live tail shows integers beyond 2^53 with every digit (`9007199254740993` no longer shows as `9007199254740992`), like the event list and details.
- On ClickHouse, live tail `ci_contains` lower-cases with the server's own Unicode data, so it matches the same events as a search (letters cased only in newer Unicode versions, such as Garay, matched in history but not in live tail).
- `@EventType` compared with a negative, fractional or too-large number (`@EventType = -1`, `@EventType > 4.5`, `@EventType in [-1, 4.5, 5]`) no longer fails or matches a rounded event type on the embedded store; it gives the same results as ClickHouse and live tail.
- On ClickHouse, an event or trace filter with many attribute comparisons (such as `a0 = 0 or a1 = 1 or ...` up to the 4096-character limit) no longer fails with a query size, parser depth, syntax tree or parser backtracking limit error (the heaviest shapes can still time out in trace search, #210).
- Trace durations no longer overflow for spans after the year 2262.
- A dashboard, alert rule, signal or notification channel change and its audit log entry are saved together: a change is never saved without its entry.
- The event histogram draws at most 120 bars, also for a time range that doesn't start on a bar boundary.
- `migrate metadata` refuses a PostgreSQL target whose only metadata is a changed setting (such as a retention policy) unless `--overwrite` is passed.
- ClickHouse TTL merges that a crash left stopped during a retention change are restarted by the next retention pass.
- A ClickHouse query cut off by the connection string's own `Timeout` is now killed on the server too.
- Sealing with bloom sidecars is about twice as fast.
- The web app shows integers beyond 2^53 exactly in event properties and aggregate results, where the browser supports it.
