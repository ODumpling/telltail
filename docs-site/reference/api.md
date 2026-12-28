# HTTP API reference

Everything the UI does goes through this JSON API, so scripts can do the same. A test checks that this page lists every endpoint the server maps, and nothing else.

## Conventions

- **Base URL**: the server's address, e.g. `http://localhost:5341`. Unknown paths under `/api`, `/health`, `/hubs`, `/ingest` and `/v1` are `404`. Other paths belong to the web app, which answers `GET` and `HEAD`: other methods get `405` with `Allow: GET, HEAD` (`404` for two-segment paths while OTLP/gRPC is on), a gRPC call (`POST` with `application/grpc`) is `404` (Unimplemented) unless it reaches a gRPC endpoint (two-segment paths while OTLP/gRPC is on, which need an ingest key), and `GET` or `HEAD` of a missing file such as `/app.js` is `404`, signed in or not.
- **Who can call it** (the Access column):

| Access | Meaning |
| --- | --- |
| Public | No sign-in |
| Ingest | An API key with ingest permission (`Authorization: Bearer <key>`, the compat header or `?apiKey=<key>`), or none when `Ingest:RequireApiKey=false` |
| Read | A signed-in user (cookie or access token), or an API key with read permission |
| Super-admin | On the [console's host](#tenants) only: a super-admin (the console's cookie, or an access token `Authorization: Bearer tts_…`) |
| Viewer, Editor, Admin | A signed-in user (cookie or [access token](#access-tokens)) with at least that role |

- **Sign-in** is the `TellTail.Auth` cookie from `POST /api/auth/login`, or for scripts a personal [access token](#access-tokens) (`Authorization: Bearer ttu_…`). Cookie requests with any method but `GET`, `HEAD` and `OPTIONS` (`POST /api/query` included), and every `POST /api/auth/*` without an access token, need the `X-TellTail-Csrf` header; ingest, the SAML assertion consumer (`POST /api/auth/saml/acs`), and access token requests without the cookie, are exempt ([Security](/operations/security#csrf-header)).
- **Errors** with a body are RFC 9457 problem details (`401`, `403` and `404` may have none), except on ingest: CLEF returns its ingest result and OTLP a `google.rpc.Status`. Validation errors are `400` with `errors: { field: [message] }`; an invalid TQL query adds `position` and `length`. Query timeouts are `503` with `code: query_timeout` (a rate change analysis that waited too long for its turn: `code: busy`), and a range wider than `Query:MaxRange` (or no `from` while it is set), or a query needing more archived data than `Storage:Archive:MaxQueryBytes` ([tiered storage](/operations/tiered-storage)), or a trace filter too large to run over its time range within the memory ClickHouse gives a query ([traces](/features/traces)), or a trace search with more candidate traces than ClickHouse may hold for it ([traces](/features/traces#memory-on-clickhouse)), is `400` with `code: range_too_large`. Selected signals too large to run with the filter ([Signals](#signals)) are `400` with `code: signals_too_large` (the reason also in `errors.signals`). A read an [access policy](/operations/access-policies) doesn't allow is `403` with `code: access_policy`, and a query, filter or signal reading an attribute it hides is `400` saying so.
- **Times** are ISO 8601. `from` is inclusive and `to` exclusive; no `from` means all time.

## Health and version

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/health/live` | Public | The process is up |
| `GET` | `/health/ready` | Public | Ready to serve |
| `GET` | `/api/version` | Public | `{ name, version, commit }` |

## Ingest

See [Sending data](/ingest/). The HTTP ingest endpoints also answer CORS preflights (`OPTIONS`) for the origins of [public keys](/ingest/browser).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `POST` | `/ingest/clef` | Ingest | Newline-delimited CLEF events → `201 { MinimumLevelAccepted, ingested, rejected, errors }` |
| `POST` | `/api/events/raw` | Ingest | Same as `/ingest/clef` |
| `POST` | `/ingest/gelf` | Ingest | One GELF message (JSON; gzip or deflate `Content-Encoding`, or a GZIP or ZLIB body) → `202`; `400` invalid, `413` larger than `Ingest:Gelf:HttpMaxMessageSize` |
| `POST` | `/api/ingest/json` | Ingest | JSON array of events → `200 { ingested }` |
| `POST` | `/v1/logs` | Ingest | OTLP/HTTP logs (protobuf or JSON) |
| `POST` | `/v1/traces` | Ingest | OTLP/HTTP traces (protobuf or JSON) |
| `POST` | `/v1/metrics` | Ingest | OTLP/HTTP metrics (protobuf or JSON): gauges, sums, histograms ([mapping](/ingest/otlp#how-otlp-maps-to-metrics)) |
| `POST` | `/v1development/profiles` | Ingest | OTLP/HTTP profiles (protobuf or JSON), the `v1development` protocol ([mapping](/ingest/otlp#how-otlp-maps-to-profiles)) → an OTLP export response; `partial_success` counts rejected profiles (including those [expanding past the request's budget](/features/profiles#limits)) and its message counts samples dropped for a value that is negative or past 2^53 |
| `POST` | `/ingest/pprof` | Ingest | One pprof profile (`profile.proto`, gzipped or not; the body, or the first file of a multipart form): `service`, `environment`, `time` (RFC 3339 or Unix seconds), `duration` (seconds), `label.<name>` → `{ ingested, dropped }` (rows stored; samples dropped for a value that is negative or past 2^53); `400` not a profile, a NUL in a parameter or a stack summing past 2^53, `413` larger than the request body limit (30 MB by default; also once unzipped) or [expanding past what a request may store](/features/profiles#limits), `415` an encoding other than gzip; see [Profiles](/features/profiles#sending-pprof) |
| `POST` | `/opentelemetry.proto.collector.logs.v1.LogsService/Export` | Ingest | OTLP/gRPC logs (on the gRPC port only) |
| `POST` | `/opentelemetry.proto.collector.trace.v1.TraceService/Export` | Ingest | OTLP/gRPC traces (on the gRPC port only) |
| `POST` | `/opentelemetry.proto.collector.metrics.v1.MetricsService/Export` | Ingest | OTLP/gRPC metrics (on the gRPC port only) |
| `POST` | `/opentelemetry.proto.collector.profiles.v1development.ProfilesService/Export` | Ingest | OTLP/gRPC profiles (on the gRPC port only) |

## Events and queries

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/events` | Read | Search: `filter` (TQL), `from`, `to`, `limit` (default 100, max 1000), `after` (cursor), `signals` (`1,4`), `order` → `{ events, next }`, newest first. `order=relevance` puts the best matches of the filter's [word searches](/query/reference#word-search) first instead (`search` outside `not`, an `if` and array elements; BM25: more occurrences of a term, in a value of fewer words, and of a term fewer of the events have, rank higher; a fuzzy word's match counts less the more edits it needs; equal scores newest first). It ranks the newest 10,000 matching events (fewer when `Query:MaxRows` is lower), read a page of 1000 at a time, and returns the first `limit` in one page: `next` is null, `ranked` is how many were ranked and `truncated` is `true` when it stopped at 10,000, so older events may match too. Not with `after` (`400`). A filter without a word search is newest first |
| `GET` | `/api/events/export` | Read | Download a search: `format` (`csv`, `json`, `clef`), `filter`, `from`, `to`, `signals`, `limit` (default and max `Query:MaxRows`); streamed newest first ([formats](/query/#export)) |
| `GET` | `/api/events/rate-change` | Read | [Rate change](/query/#rate-change): the property values whose share of the events matching `filter` and `signals` changed most from the baseline window (`baselineFrom`, `baselineTo`; default the window as long just before `from`) to the spike window (`from`, `to`, required); `limit` (default 25, max 100) → `{ from, to, baselineFrom, baselineTo, events, baselineEvents, properties, changes, truncated }` (`properties`: how many were compared). Each change: `property` (`name` as TQL, and `builtIn`, `path` or `resource`), `value`, `label` (an `@EventType`'s message template), `events`, `baselineEvents`, `share`, `baselineShare` (each at most 1), `change` (share minus baseline share), `ratio` (null with no baseline events), `zScore` (two-proportion; of windows that overlap, of each window's events outside the other, each event counted once; null when a window has no events, or has events but none outside the other), `significant` (one of `events` and `baselineEvents` at least 5, and \|`zScore`\| at least 1.96 when one value was compared, more for more: the 5% chance shared equally among the properties compared that have a value on 5 events or more in the two windows together, then among each one's such values, counted past the values compared, 2.81 for one property with 10; Fisher's exact test against the same share instead when a window would have under 5 events of the value, or of the rest, were the change chance; or `zScore` null, when a window has no events; never when `zScore` and `change` differ in sign, when windows overlap and one has events but none outside the other, or for a value ordinary for its attribute: one of many that each come and go in both windows, such as a session among sessions, or one cut in two where the windows meet; with overlapping windows, `events` and `baselineEvents` as `zScore` counts them). Changes under 0.005 are left out, unless the windows overlap and the change of each one's events outside the other (as `zScore` judges it) is 0.005 or more and `significant`. Order: significant changes first, then the largest change; at most 3 values per property unless fewer than `limit` would be returned. `truncated` when more changes were found (also values left out because a filter can't name them: objects and arrays) or a property had more values than were compared (which may have changed too). Windows include their start and exclude their end and may overlap, but not be the same window (400); `Query:MaxRange` applies from the earlier start to the later end. At most 2 analyses run at once; one still waiting for its turn half of `Query:Timeout` after the request started is `503` with `code: busy` |
| `GET` | `/api/events/patterns` | Read | [Log patterns](/features/log-patterns) of a search: `filter`, `from`, `to`, `signals` as `/api/events`, `limit` (default 50, max 200 and `Query:MaxRows`) → `{ total, groups, truncated, from, to, bucket, times, patterns, trendsOmitted }`, the most events first: each pattern's `key` (`@Pattern`; null for events stored before patterns, with their `eventType`), `text`, `templated`, `count`, `sample` (the latest message), `filter` (TQL for its events) and `trend` (events per bucket of `times`, at most 40; `bucket` its width, null without trends; `trendsOmitted` when `Query:MaxRows` can't hold them for every pattern listed). `from` is the trends' start: the range's, else the day of the oldest matching event; they end at `to` (else now, or `from` when later), and without a `to` events dated later count in the last bucket. `from` and `to` are clamped to the times events can have (1970 to 2149-06-06); a range of over 40 years has buckets of whole days (`bucket` such as `1643d`). Counts and trends are separate queries, so events stored between them can make a trend differ from its count |
| `GET` | `/api/events/{id}` | Read | One event by UUID: the [pinned](/features/pinned-events) copy if pinned, else the stored event (`404` if neither) |
| `GET` | `/api/events/{id}/computed` | Read | Each [computed field](/features/computed-fields)'s value for one event (found as above), sorted by name → `[{ name, value, error }]`: `value` is the property's JSON value, a number or text, or null when it has none; `error` when the definition no longer parses. `[]` when there are no computed fields |
| `GET` | `/api/events/{id}/context` | Read | [Surrounding events](/query/#surrounding-events): `limit` per side (default 25, max 1000), `same` (`service`, `resource`, `trace`), `direction` (`both`, `older`, `newer`), `after` (cursor, with `older` or `newer`); each side within a day of the event → `{ event, older, newer, from, to }` (`from`/`to`: that window) |
| `POST` | `/api/query` | Read | Aggregate: `{ query, from, to, openEnd, limit, signals, variables, filters, rollups }` (limit default the query's own `limit`, else 1000; max 10000; `signals` narrow the `where` as in [Signals](#signals); without `to`, the query runs up to the instant it ran, its `now()`, so events and metric points stamped later aren't counted, and a `from` after that instant is an empty range ending at `from`; `openEnd: true` leaves a range without `to` open instead, as the list endpoints (`GET /api/events`, `/api/metrics`, `/api/traces`) always do, so it counts what they list, stamped after now included: the Events histogram uses it; ignored when `to` is given; an open range is checked against `Query:MaxRange` up to the clock, as the list endpoints check it) → `{ columns, rows, truncated, drilldown?, rollup? }`. A `select` query a [rollup](/features/rollups) answers (or a piped query of `where` stages then a `stats` it answers: [which](/features/rollups#which-queries-read-a-rollup)) is read from its buckets (which may count events [retention has deleted since](/features/rollups#retention)) for the part of the range it has built, the rest from the events, and the result has `rollup`: `{ id, name, from, to }`, its buckets read from `from` (null: from the start) to `to`; `rollups: false` reads the events alone. `variables` (a [dashboard's](/features/dashboards-alerts#variables): `{ "service": ["api", "web"], "env": null }`, null or `[]` for All; at most 20, 100 values each of up to 1000 characters, the most a value can be when a query runs, as typed in a text variable) are what the query's `{{name}}` stand for, bound as literals ([reference](/query/reference#dashboard-variables)); without them a `{{name}}` is a `400`, and so is a query they would add over 1024 values or 32768 characters to (each value counted every time the query uses its variable). `filters` (a dashboard's [ad-hoc filters](/features/dashboards-alerts#ad-hoc-filters): `[{ property, operator, value }]`, at most 20; errors keyed `filters[i]`) are ANDed with the `where`. With either, the result also has `query`: the query as run, printed back as TQL (without the signals), which parses again on its own, to the same columns of the same names but those an All variable renames (a piped query's is named with `as`: [reference](/query/reference#dashboard-variables)), with only the parentheses precedence needs, so it nests no deeper than the query (but for a variable's values in what names a column: a level more for each doubling of them); left out when it can't be one: longer than a query can be (4096 characters), or with an `if` that an All variable left with a condition that is always true ([reference](/query/reference#dashboard-variables)). A result can also have `drilldown` (optional), how a row opens what it counts ([drilldowns](/features/dashboards-alerts#drilldowns)): `{ where, keys, nulls, readsNow, bucket, now, from, to, signalsInWhere }`, `where` the query's `where` as run (variables and filters written in, `now()` written as the instant the query ran; without the signals unless `signalsInWhere`; null without one), `keys` per column the TQL a group key's value is compared with (`@Service`, `Bytes / 1024`, `if @Level = 'Error' then 'bad' else 'ok'`, `now()` written as that instant too; null for `time()`, aggregates, a key no comparison stands for and one with a computed field defined with `now()`), `nulls` (left out unless a key needs one) per column the filter for its group of no value in place of `key = null`: a number expression's, which also holds its overflows to infinity (`(N * 10 = null or N * 10 > 1.7976931348623157E+308 or N * 10 < -1.7976931348623157E+308)`), `readsNow` (left out unless a key needs it) per column true for a key left out because it has a computed field defined with `now()` (rather than because no comparison stands for it), `bucket` the `time()` width in ms (else null), `now` the instant the query ran (ISO 8601 in UTC, whole milliseconds: `2026-12-03T10:00:00.124Z`), `from` and `to` the range the result ran over (`from` left out without one; `to` as given, else `now`, or `from` when that is later, and left out with `openEnd`; both as given, to the 100 ns), `signalsInWhere` (left out when false) true when the signals use `now()` and are written into `where` as they ran, so a row opens without them; a row's filter is `where and key = value ...`, each value a TQL literal (`= null`, or its `nulls` filter, for the group of no value), over its bucket (within `from` and `to`), else `from` to `to`. A metric query's adds `metric` (`metric rate(x)`) and `groupBy`, for the metrics explorer. Left out when the `where` can't be written out as a filter (or uses a computed field defined with `now()`, which would be read again), and for a metric query when its `where` or group keys don't print to parse again. A [metric query](/query/reference#metric-queries) returns the same shape; it takes `variables` but no `signals` or `filters` (`400`). A [piped query](/query/reference#piped-queries) returns its rows in the same shape (its `limit` the smallest of its `limit` stages), with no `drilldown`; a column of a `stats` key or aggregate named otherwise (`count(*) as n`, `time(5m) as t`, also through `eval m = n`) has `of`, that key's or aggregate's text (`count(*)`), so charts still fill a count's empty buckets with 0 and read a time bucket's width; `signals` and `filters` narrow the events its first stage reads (and those a `join` stage's query reads), and a `lookup` stage naming a table that isn't there, or one of more than 10,000 rows or 1 MB, or a `join` stage's query giving more than 100,000 rows, is a `400` |
| `GET` | `/api/metrics` | Read | Metrics with a data point in `from`/`to`, by name then type → `{ metrics: [{ name, type, unit, description, temporality, monotonic, points, lastSeen }], truncated }` (`type`: `gauge`, `sum` or `histogram`; `temporality` and `monotonic` as of the newest point); `limit` (default 1000, max 10000), `truncated` when more matched. Metric reads (this, attributes and metric queries) count only the series a caller's [access policies](/operations/access-policies) allow: each policy's [metric filter](/operations/access-policies#metric-filter), or else its filter when that reads only `@Service`, `@Environment` and `@Resource.<key>` (never the series carrying a hidden attribute); they are `403` (`code: access_policy`) to one whose filter reads anything else without a metric filter |
| `GET` | `/api/metrics/attributes` | Read | `name` (required), `from`, `to`: the attribute and resource attribute names on that metric's newest 1000 data points (for a caller an [access policy](/operations/access-policies) restricts, its newest 1000 allowed points, without a hidden name) → `{ attributes, resource }` |
| `GET` | `/api/profiles/types` | Read | Services and profile types with a profile that started in `from`/`to` → `{ types: [{ service, type, unit, profiles, total, lastSeen }], truncated }` (`profiles`: distinct profile ids, exact up to 4,000 and approximate past that on ClickHouse; `total`: the samples' values summed); `limit` (default 1000, max 10000). The profile reads count only what a caller's [access policies](/operations/access-policies) allow when their filter reads only `@Service`, `@Environment`, `@Resource.<key>` and `@Timestamp`, and are `403` (`code: access_policy`) to one whose filter reads anything else (this applies to the flame graph and series too) |
| `GET` | `/api/profiles/flamegraph` | Read | `type` (required, `sample type:unit`, e.g. `cpu:nanoseconds`), `service`, `from`, `to`, `traceId`, `spanId`, `maxNodes` (default 2048, 16 to 20000): the samples of the profiles overlapping the range merged into a call tree → `{ names, nodes: [{ name, parent, total, self }], total, truncated, functions: [{ name, self, total }] }` ([format](/features/profiles#api)) |
| `GET` | `/api/profiles/series` | Read | As the flame graph (no `maxNodes`), plus `step` (seconds; default about 100 buckets over the range, widened to at most 1000): values summed per bucket by when each profile started → `{ step, points: [{ time, value }] }` |
| `GET` | `/api/properties` | Read | Attribute names and sample values of recent events (autocomplete) → `{ sampled, attributes, resource }` |
| `GET` | `/api/traces` | Read | Traces with a span matching `filter` (span TQL): `from`, `to`, `sort=start\|duration`, `limit` (default 100, max 1000) → `{ traces, truncated }`; on ClickHouse, `400` with `code: range_too_large` when the candidate traces a query of the search holds (those with a span in the window or range it reads that matches the filter and the caller's scope, leaving out either that is heavy) pass [its cap](/features/traces#memory-on-clickhouse) (from ClickHouse 26.10 they spill to disk first, and when the set spills only about 5 times as many as fit in memory are refused; see there for small caps and settings profiles) ("Too many traces in this time range; narrow it or add a filter.") |
| `GET` | `/api/traces/service-map` | Read | [Service map](/features/service-map): services and the calls between them from spans starting in `from` (default an hour before `to`, or `Query:MaxRange` when shorter) to `to` (default now) → `{ from, to, nodes, edges, truncated }` (the 1000 busiest nodes, plus the other ends of the kept edges, and the 1000 busiest edges) |
| `GET` | `/api/traces/{traceId}` | Read | One trace's spans → `{ traceId, spans, truncated }` |
| `GET` | `/api/traces/services` | Read | [Service performance](/features/service-performance): requests, rate, errors, error rate and p50/p95/p99 per service in `from` (default an hour before `to`, or `Query:MaxRange` when shorter) to `to` (default now) and in the period as long before; `sort=requests\|errors\|errorRate\|p50\|p95\|p99`, `limit` (default and max 1000) → `{ from, to, previousFrom, services, truncated }` |
| `GET` | `/api/traces/services/{service}/operations` | Read | The same per operation (span name) of the service, plus the service's own (`total`) and, given `operation`, that operation's (`selected`, listed or not; null without requests) → `{ from, to, previousFrom, service, total, selected, operations, truncated }` |
| `GET` | `/api/traces/services/{service}/latency` | Read | The service's (or `operation`'s) latency histogram, log-scale buckets, both periods → `{ from, to, previousFrom, service, operation, buckets }` |
| `GET` | `/api/traces/services/{service}/series` | Read | The service's (or `operation`'s) requests per step (at most 60) of the range → `{ from, to, stepSeconds, service, operation, points }` |

## Live tail

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET`, `POST` | `/hubs/tail` | Read | SignalR hub (WebSockets): stream `Tail(filter, signals)` yields `{ events, dropped }` batches. An access token may also come as `?access_token=` here (only here) |
| `POST` | `/hubs/tail/negotiate` | Read | SignalR connection negotiation |

## Sign-in

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/auth/state` | Public | `{ enabled, setupRequired, user, oidc, ldap, saml, windows }` (`user`: `{ userName, role, access }`, `access` null unless [access policies](/operations/access-policies) restrict the user: `{ policies, filtersRows, hidden, refused, problem }`, the names of their policies, whether they filter rows, the hidden attribute names, the reads their policies refuse (`errors`, `serviceMap`, `servicePerformance`, `profiles`, `httpChecks`, `storage`, `metrics`) and why they can't be applied; `oidc`, `ldap` and `saml`: `{ displayName }` when that sign-in is configured; `windows`: `{ displayName, autoSignIn }`) |
| `POST` | `/api/auth/setup` | Public | First-run: `{ userName, password }` creates the first Admin and signs in |
| `POST` | `/api/auth/login` | Public | `{ userName, password }` → sets the sign-in cookie and answers the signed-in `user` as `/api/auth/state` does (`{ userName, role, access }`). With [LDAP](/operations/security#directory-sign-in-ldap) on, directory accounts sign in here too: `403` when the directory accepts the password but TellTail doesn't let the account in, `503` when the directory can't be reached |
| `POST` | `/api/auth/logout` | Public | Clears the cookie (with an access token: nothing to sign out, `204`) |
| `GET` | `/api/auth/oidc/login` | Public | Starts OIDC sign-in (`?redirect=`); only when OIDC is configured |
| `GET` | `/api/auth/saml/login` | Public | Starts [SAML sign-in](/operations/security#single-sign-on-saml) (`?redirect=`): sets a state cookie and redirects to the identity provider; only when SAML is configured. Over [its rate limit](/operations/security#single-sign-on-saml), here and at the assertion consumer: `303` to `/login?error=busy` |
| `POST` | `/api/auth/saml/acs` | Public | Assertion consumer: the identity provider posts `SAMLResponse` here (form, at most 512 KiB). Exempt from the CSRF header; validated, then `303` to `/api/auth/saml/complete` |
| `GET` | `/api/auth/saml/complete` | Public | Finishes sign-in in the browser that started it (its state cookie), then redirects to `redirect` or `/login?error=…` |
| `GET` | `/api/auth/saml/metadata` | Public | TellTail's SAML service provider metadata (XML): entity ID, assertion consumer URL, its certificate when `CertificateFile` is set |
| `GET` | `/api/auth/windows/login` | Public | [Windows integrated sign-in](/operations/security#windows-integrated-sign-in) (`?redirect=`); only when it is on. Without credentials: `401` with `WWW-Authenticate: Negotiate` (and a page leading back to `/login?error=windows`); once the browser answers, sets the sign-in cookie and redirects to `redirect`, or to `/login?error=denied`, `ntlm` or `failed`. Over its rate limit: `303` to `/login?error=busy`. Over HTTP/2 or HTTP/3: the request is reset with `HTTP_1_1_REQUIRED` (`H3_VERSION_FALLBACK`), which browsers retry over HTTP/1.1 |

## Access tokens

A personal access token signs scripts and the [command-line client](/guide/cli) in as you, with your current role: send `Authorization: Bearer ttu_…`. Tokens expire (default 90 days, at most 365), can only be created from a cookie sign-in (not with another token; nor can a token create users, set passwords, enable users or raise roles), and end when you revoke them, when an Admin disables you, resets your password or deletes you. With `Auth:Enabled=false` there are no tokens (and none are needed). They are not ingest keys: ingest takes [API keys](#users-and-api-keys).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/auth/tokens` | Viewer | Your tokens → `[{ id, name, prefix, createdAt, expiresAt, lastUsedAt }]` (`lastUsedAt` to within 5 minutes; never the token) |
| `POST` | `/api/auth/tokens` | Viewer | `{ name, expiresInDays? }` (1–365, default 90) → `201 { accessToken, token }` (the only time the token is returned); `403` with an access token |
| `DELETE` | `/api/auth/tokens/{id}` | Viewer | Revoke one of your tokens (works with that token too) |
| `GET` | `/api/users/{id}/tokens` | Admin | A user's tokens |
| `DELETE` | `/api/users/{id}/tokens/{tokenId}` | Admin | Revoke a user's token |

## Users and API keys

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/users` | Admin | List users: `[{ id, userName, role, disabled, sso, ldap, windows, groups, groupsUpdatedAt, groupsProvider }]` (`sso`: signs in with OIDC or SAML; `ldap`: with a directory account; `windows`: with Windows integrated sign-in; `groups`: the groups their last such sign-in recorded, `groupsProvider` (`OIDC`, `SAML`, `LDAP`, `Windows`) at `groupsUpdatedAt`, null if none has since TellTail recorded groups; see [access policies](/operations/access-policies#groups)) |
| `POST` | `/api/users` | Admin | `{ userName, password, role }`; user names up to 256 characters; `403` with an access token |
| `PATCH` | `/api/users/{id}` | Admin | `{ role?, disabled? }`; disabling also revokes the user's access tokens; `403` with an access token for enabling a user or raising a role (demoting and disabling work) |
| `POST` | `/api/users/{id}/password` | Admin | `{ password }`: reset; ends the user's sessions and revokes their access tokens; `403` with an access token; `409` for a user linked to the directory while LDAP is on |
| `DELETE` | `/api/users/{id}` | Admin | Delete a user. Alert rules they saved go on, except those of a user an [access policy](/operations/access-policies#alert-rules) applies to, which stop until someone saves them again |
| `GET` | `/api/apikeys` | Admin | List keys (never the tokens) |
| `POST` | `/api/apikeys` | Admin | `{ title, permissions: ["ingest","read"], minimumLevel?, appliedProperties?, public?, allowedOrigins?, requestsPerMinute?, clientRequestsPerMinute? }` → `201 { apiKey, token }` (the only time the token is returned). `public: true` makes a [public (browser) key](/ingest/browser): ingest only, `allowedOrigins` required, rate limits optional (the `Ingest:Browser:*` defaults when left out) |
| `DELETE` | `/api/apikeys/{id}` | Admin | Revoke |
| `PUT` | `/api/apikeys/{id}/browser` | Admin | A public key's `{ allowedOrigins, requestsPerMinute?, clientRequestsPerMinute? }`, replacing what it had → the key; `409` for a secret or revoked key; see [Browser ingest](/ingest/browser) |
| `PUT` | `/api/apikeys/{id}/redaction` | Admin | `{ rules: [{ pattern, action }] }`, actions `mask`, `drop`, `keep` |
| `PUT` | `/api/apikeys/{id}/ingest-filters` | Admin | `{ filters: [{ filter, mode }] }`, modes `drop`, `keep`; see [Ingest filters](/ingest/filters) |
| `PUT` | `/api/apikeys/{id}/pipeline` | Admin | `{ processors: [{ type, condition, ignoreFailure, ... }] }` → `{ processors, warnings }`; `409` for a revoked key or one without the ingest permission; see [Parsing pipelines](/ingest/pipelines) |

## Access policies

[Access policies](/operations/access-policies) limit which events, spans and metric data points, and which of their attributes, some users and read keys can read. A change applies at once.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/access-policies` | Admin | List policies: `[{ id, name, description, filter, hiddenAttributes, roles, groups, groupSids, userIds, apiKeyIds, createdAt, updatedAt, version, problem, metricFilter, metricsRefused }]` (`groups` as listed, a Windows group listed by `DOMAIN\Group` name as that name; `groupSids`: the SID each such name was looked up as and is matched by, by name; `problem`: why it can't be applied, its callers then reading nothing; null when it can; `metricsRefused`: it keeps metrics from its callers, its filter reading more than `@Service`, `@Environment` and `@Resource.<key>` without a `metricFilter`) |
| `GET` | `/api/access-policies/{id}` | Admin | One policy |
| `POST` | `/api/access-policies` | Admin | `{ name, description?, filter?, metricFilter?, hiddenAttributes?, roles?, groups?, userIds?, apiKeyIds? }` → `201` with the policy. `filter` is a TQL filter that must suit events and spans; `metricFilter` is a TQL filter on [metric data points](/operations/access-policies#metric-filter) that reads only their attributes, `@Name`, `@Service`, `@Environment` and `@Resource.<key>` (`400` on `metricFilter` for `@Timestamp`, `hour_of_day` or `day_of_week`); `hiddenAttributes` are names as TQL writes them (`Email`, `` `user.email` ``, `@Resource.host.name`); `roles` are `Viewer` and `Editor`; `groups` are up to 100 [single sign-on and directory groups](/operations/access-policies#groups) of 1–512 characters (trimmed, each once; a SID, DN, group name or claim value, not checked to exist; or a Windows `DOMAIN\Group` name, [looked up as its SID](/operations/access-policies#windows-group-names) on save, with Windows sign-in on a server on Windows, and refused when it can't be); `apiKeyIds` are keys that aren't public |
| `PUT` | `/api/access-policies/{id}` | Admin | The same fields, replacing what it had (but `metricFilter` left out keeps the policy's own; send `null` to remove it), and `version?` (the one read): `409` when it changed since (or another policy has the name). A `DOMAIN\Group` name the policy holds keeps its SID unless `lookUpGroupsAgain: true` looks every name up again |
| `DELETE` | `/api/access-policies/{id}` | Admin | Delete a policy: its callers read without it at once |

## Settings

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/redaction` | Admin | `{ rules, defaults }` |
| `PUT` | `/api/redaction` | Admin | `{ rules: [{ pattern, action }] }`, actions `mask`, `drop` |
| `GET` | `/api/ingest-filters` | Admin | `{ filters }`: the global ingest filters |
| `PUT` | `/api/ingest-filters` | Admin | `{ filters: [{ filter, mode }] }`, modes `drop`, `keep` |
| `GET` | `/api/pipelines` | Admin | `{ processors }`: the global parsing pipeline |
| `PUT` | `/api/pipelines` | Admin | `{ processors: [{ type, condition, ignoreFailure, ... }] }` → `{ processors, warnings }`; see [Parsing pipelines](/ingest/pipelines#api) |
| `GET` | `/api/pipelines/patterns` | Admin | The named patterns: `[{ name, pattern, type, description }]` |
| `POST` | `/api/pipelines/test` | Admin | `{ processors, line` or `event, scope, keyId? }` → `{ input, output, steps, warnings }`: runs a draft pipeline on a sample; nothing is saved |
| `GET` | `/api/lookup-tables` | Admin | `[{ name, columns, rows, bytes, createdAt, updatedAt, usedBy }]`: the lookup tables, and the pipelines that use each; see [Enrichment](/ingest/enrichment#api) |
| `GET` | `/api/lookup-tables/{name}` | Admin | One table, with `preview`: its first 20 rows |
| `GET` | `/api/lookup-tables/{name}/csv` | Admin | The table's CSV file |
| `PUT` | `/api/lookup-tables/{name}` | Admin | The CSV file (the body, or the multipart file `file`) → the table: `201` added, `200` replaced; `400` not a valid table, `413` over 10 MiB, `409` over the limits or dropping a column a pipeline uses |
| `DELETE` | `/api/lookup-tables/{name}` | Admin | `204`; `409` while a pipeline uses it |
| `GET` | `/api/retention` | Admin | `{ eventsDays, spansDays, metricsDays, profilesDays, auditDays, lastRun }` |
| `PUT` | `/api/retention` | Admin | `{ eventsDays, spansDays, metricsDays, auditDays }` (null or omitted = forever) |
| `POST` | `/api/retention/run` | Admin | Run retention now → the run's result |
| `GET` | `/api/audit` | Admin | `action`, `actor`, `target`, `outcome`, `from`, `to`, `before`, `limit` (default 100, max 500) → `{ entries, next }` |
| `GET` | `/api/admin/storage` | Viewer | Storage usage (events, spans under `spans`, metric data points under `metrics`, profile samples under `profiles`, with `missingFramesFiles`: the paths, relative to the data folder, of embedded profile segments' [frames files](/features/profiles#how-samples-are-stored) that are missing, and `cutSegmentCount` and `cutSegmentBytes`: embedded profile segments written in [smaller row groups](/operations/storage-usage#profile-segments-in-smaller-row-groups) for deep stacks, each such segment listing its `rowGroupRows` (left out for others); on embedded storage `sidecarBytes`, for events and under each signal, counts the files beside its segments, apart from `segmentBytes` and in `totalBytes`, and `rollupBytes` the [rollup segment files](/features/rollups#in-the-embedded-store), in `totalBytes` too) and the last retention run; refused (`403`) to a caller any [access policy](/operations/access-policies) applies to |
| `GET` | `/api/admin/storage/usage` | Admin | `by` (`service`, `level`, `eventType`, `signal`, `time`), `from`, `to` (default the last 24 hours), `top` (default 10, max 100), `sort` (`bytes`, `events`), `bytes` (`false`: count events only) → `{ by, from, to, total, groups: [{ key, label, events, bytes }], other, bucketMs, skipped }`: events and estimated bytes; see [Storage usage](/operations/storage-usage) |

## Forwarding

See [Event forwarding](/operations/forwarding). Each output's `status` is the answering node's own.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/forwarding/outputs` | Admin | `{ enabled, outputs: [{ id, name, kind, url, hasApiKey, apiKeyHeader, filter, pluginInstanceId, enabled, createdAt, updatedAt, status }] }`; `status`: `{ queueBytes, queueEvents, lagSeconds, lastSuccessAt, lastError, lastErrorAt, sent, dropped, filterInvalid }` (null when this node doesn't forward). The API key is never returned |
| `POST` | `/api/forwarding/outputs` | Admin | `{ name, kind, url, apiKey?, apiKeyHeader?, filter?, pluginInstanceId?, enabled? }`, kinds `otlp`, `clef`, `plugin` (a [plugin](/features/plugins) instance with the `output` capability instead of `url` and key) → `201`; at most 20 outputs (`409`) |
| `PUT` | `/api/forwarding/outputs/{id}` | Admin | Same body; `apiKey` left out or null keeps the saved key, `""` removes it |
| `DELETE` | `/api/forwarding/outputs/{id}` | Admin | Delete the output and its queues (other nodes' at their next refresh) |
| `POST` | `/api/forwarding/outputs/{id}/test` | Admin | Send one test event to the output as saved → `{ delivered, error }` |

## Backups

See [Backup and restore](/operations/backup). The passphrase is never recorded.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/admin/backup` | Admin | Scheduled backups: `{ schedule: { enabled, directory, intervalSeconds, retain, maxAgeSeconds }, lastRun: { at, succeeded, file, rows, error }, lastSuccessAt, nextRunAt, files: [{ name, size, createdAt }], filesError }` (`lastRun` is the answering node's; `directory` is null in a [tenant](/operations/tenants)) |
| `POST` | `/api/admin/backup` | Admin | `{ passphrase }` (at least 12 characters) → the encrypted backup file (`application/octet-stream`, `telltail-metadata-<time>.ttbackup`); `409` with `code` `too_large` when it would be larger than a restore takes, `busy` when the metadata store stayed locked (try again) |
| `POST` | `/api/admin/backup/restore` | Admin | Multipart form: `archive` (the file, at most 256 MiB) and `passphrase`. Replaces all metadata → `{ createdAt, schema, serverVersion, provider, rows, tables: [{ table, rows }] }`; refused with `400` or `409` and a `code`: `wrong_passphrase`, `not_a_backup`, `damaged`, `invalid`, `no_admin` (`400`); `newer_schema`, `newer_format`, `older_schema`, `too_large` (the file over 256 MiB, or its contents uncompressed; a request well over it may get `413`), `busy` (another restore is running, or a database lock couldn't be taken; try again) (`409`) |

## Event data snapshots

See [Event data snapshots](/operations/snapshots). Embedded store only; restoring is the server's `snapshot restore` command.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/admin/snapshots` | Admin | `{ supported, configured, destination, schedule: { enabled, intervalSeconds, retain, maxAgeSeconds }, running, currentId, lastRun: { at, succeeded, scheduled, id, files, copiedFiles, copiedBytes, snapshotsDeleted, error, warning }, lastSuccessAt, nextRunAt, snapshots: [{ id, createdAt, scheduled, own, serverVersion, segments, hotRows, files, bytes, copiedFiles, copiedBytes, missingFiles }], unreadable, snapshotsError, recentRuns }`, snapshots newest first (`own`: taken by this server's store, not one it took the destination over from; listed at most a minute before), `recentRuns` the last 20 runs like `lastRun`, newest first, `destination` null until `Snapshots:Destination` is set (`configured` false), and in a [tenant](/operations/tenants); `supported` is false on ClickHouse |
| `POST` | `/api/admin/snapshots` | Admin | Take a snapshot now, in the background → `202` `{ running, destination, id }` (the id shows as `currentId`, then as `lastRun.id` and in `recentRuns`); `409` with `code` `busy` while one is being taken, `not_configured` without `Snapshots:Destination`, `not_embedded` on ClickHouse |

## Storage migration

See [Migration](/operations/migration#from-the-ui). Only while the server runs on the embedded store.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/admin/storage/migration` | Admin | Status and progress; `lostFrameNames`: the copy (or, with `cutOverStopped`, the cutover) stopped at a profile segment whose frames file is lost; `cutOverPlaceholders`: the next cutover copies such names as placeholders |
| `POST` | `/api/admin/storage/migration/test` | Admin | Test a ClickHouse connection |
| `POST` | `/api/admin/storage/migration` | Admin | Start copying |
| `POST` | `/api/admin/storage/migration/pause` | Admin | Pause |
| `POST` | `/api/admin/storage/migration/resume` | Admin | Resume; `?unknownFrames=placeholder` copies frame names lost with a frames file as `<unknown frame …>` (this run only, default `fail`; after `cutOverStopped`, the cutovers that follow too, until one switches or a copy stops at lost frame names) |
| `POST` | `/api/admin/storage/migration/cutover` | Admin | Copy the rest, verify and switch. `409` when refused, nothing switched: not ready, verification failed, or something to wait out and retry (a ClickHouse mutation still running, the tables changed during the check); the title says what to do. A problem with `retryable: true` (a `409`, or `503` for a shutdown) needs nothing fixed: cut over again once it has passed. `400` when ClickHouse can't be reached, `500` for other failures |

## Signals

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/signals` | Viewer | List signals |
| `GET` | `/api/signals/{id}` | Viewer | One signal |
| `POST` | `/api/signals` | Editor | `{ title, filter, group? }`: `group` (at most 100 characters; empty or missing = none) is trimmed, and takes the spelling of an existing group that differs only by case (the spelling of its lowest-id signal) |
| `PUT` | `/api/signals/{id}` | Editor | `{ title, filter, group? }`: omitting `group` (or sending it empty) ungroups the signal. Changing only the case of its own group renames the group: every signal in it takes the new spelling. `403` when an alert rule your [access policies](/operations/access-policies#alert-rules) keep from you, or a [report](/operations/access-policies#scheduled-reports) that reads more than you may, uses it (also for `DELETE`) |
| `DELETE` | `/api/signals/{id}` | Editor | Delete (`409` naming the alert rules that use it) |

Signals are returned as `{ id, title, filter, group, createdAt, updatedAt }`. Wherever `signals` ids are taken (events search and export, `/api/query`, live tail, alert rules), selected signals in the same group (compared ignoring case) are ORed, the groups and each ungrouped signal are ANDed, and the request's own filter or `where` is ANDed on the end. At most 50 ids; unknown ids are ignored. Together, the signals and that filter (for `/api/query` and alert rules, the whole query) can have at most 10,000 terms, and the signals' values at most 512 KB as sent to the store (and 960 KB with the request's own) ([how they count](/features/live-tail-signals#size-limit)); more is refused before the query runs: `400` with `code: signals_too_large` (live tail: the stream fails with the reason; saving an alert rule: `errors.signalIds`; an anomaly rule's chart, `GET /api/alerts/{id}/anomaly`, of a rule whose signals grew past it: `signals_too_large`).

## Computed fields

Named values computed from each event when a query reads them (`$name` in TQL). See [Computed fields](/features/computed-fields).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/computed-fields` | Viewer | List computed fields, by name |
| `GET` | `/api/computed-fields/{id}` | Viewer | One computed field |
| `POST` | `/api/computed-fields` | Editor | `{ name, kind, source?, pattern?, expression?, description? }` → `201`. `kind` is `regex` (`source`: the text property it reads, such as `@Message`; `pattern`: the regular expression) or `expression` (`expression`: TQL). A leading `$` on `name` is dropped. `400` with `errors` per input, and `spans.{input}` (`{ position, length }` in that input) where the parser points; `409` past 100 fields |
| `PUT` | `/api/computed-fields/{id}` | Editor | Same body. `409` (`title` naming them) when signals, alert rules or dashboard panels use the field and it is renamed (other than its case), or redefined so that one of them no longer parses. `403` when an alert rule your [access policies](/operations/access-policies#alert-rules) keep from you, or a [report](/operations/access-policies#scheduled-reports) that reads more than you may, uses it, in its query, a signal or its dashboard (also for `DELETE`) |
| `DELETE` | `/api/computed-fields/{id}` | Editor | Delete (`409` naming the signals, alert rules and dashboard panels that use it) |

Computed fields are returned as `{ id, name, kind, source, pattern, expression, description, definition, type, error, createdAt, updatedAt }`: `definition` is the field as TQL (a regex field's is `extract(source, 'pattern')`), `type` is `text`, `number` or `property` (it stands for a property), and `error` says why a stored definition no longer parses (`type` is then null).

## Rollups

Counts, sums, minimums and maximums of a `select` query kept per time bucket, which long-range queries read instead of every event. See [Rollups](/features/rollups).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/rollups` | Viewer | List rollups, by name |
| `GET` | `/api/rollups/{id}` | Viewer | One rollup |
| `POST` | `/api/rollups` | Editor | `{ name, query, interval, retainDays?, description? }` → `201`. `query` is a `select` of `count(*)`, `count(p)`, `sum`, `avg`, `min` and `max`, with an optional `where` (no `now()`) and up to 7 `group by` keys (no `time()`); `interval` is the bucket width, whole minutes from `1m` to `1d` (`5m`, `1h`); `retainDays` (1–3650; null keeps them for good) how long buckets are kept. `400` with `errors` per input, and `position` and `length` in `query` where the parser points; `409` past 50 rollups |
| `PUT` | `/api/rollups/{id}` | Editor | Same body. A new `query` (other than how it is written) or `interval` builds the buckets again from the events |
| `POST` | `/api/rollups/{id}/rebuild` | Editor | Build the buckets again from the events (after events were imported with the `migrate events` command, which bypasses ingest) |
| `DELETE` | `/api/rollups/{id}` | Editor | Delete; queries read the events at once, and the leader deletes its buckets a few minutes later |

Rollups are returned as `{ id, name, description, query, interval, retainDays, status, builtTo, error, managed, createdAt, updatedAt, rows, bytes, large }`: `status` is `pending` (not started yet), `building` (catching up with the events), `ready` (up to the newest closed buckets), `failing` (the leader's last pass couldn't build it: `error` says why; each pass tries again) or `error` (its query no longer parses: `error` says why); `builtTo` is the time every bucket before has been built to (null until it starts); `managed` is true for one a [template directory applied at startup](/features/templates#rollups-managed-by-the-startup-apply) declared: it can still be changed or deleted here, but a start that applies the directory sets it back (or deletes it, once the directory no longer declares it). The mark stays until the rollup is deleted. `rows` is the rows its buckets take (one per bucket and group) and `bytes` about how many bytes on disk (both null until it starts, and from `POST` and `/rebuild`; [Storage](/features/rollups#in-the-embedded-store)); `large` is true at 1 GiB or 100,000,000 rows, when the Rollups page suggests fewer group-by keys, a longer interval or a shorter retention.

## Workspaces

Shared workspaces are seen by everyone and managed by Editors; personal ones only by their owner (another user's answers 404). See [Workspaces](/features/workspaces).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/workspaces` | Viewer | The shared workspaces and the caller's own → `[{ id, title, shared, canEdit, isDefault, signalIds, dashboardIds, queries, createdAt, updatedAt, version }]`; `version` goes up on every change |
| `GET` | `/api/workspaces/{id}` | Viewer | One workspace |
| `POST` | `/api/workspaces` | Viewer (shared: Editor) | `{ title, shared, signalIds, dashboardIds, queries: [{ title, kind, query, signalIds? }] }` → `201`. `shared` is false by default (true while sign-in is off); `kind` is `events`, `aggregates` or `traces`; a query's `signalIds` (events and aggregates only) are selected when it runs. Ids of signals and dashboards that don't exist are left out. `400` past 50 personal workspaces per user or 500 shared |
| `PUT` | `/api/workspaces/{id}` | Owner (shared: Editor) | Same body, plus optional `version`: the `version` the edit started from. Replaces the title and lists (shared or personal can't change); `409` if it changed since, or if another change committed while this one ran |
| `POST` | `/api/workspaces/{id}/items` | Owner (shared: Editor) | `{ signalIds?, dashboardIds?, queries? }`: adds to what the workspace holds, keeping everything else (so it never undoes another change) → the workspace. Adding only what it holds already changes nothing (no new `version`, no audit entry). Errors in `queries` are keyed by position in this request; `409` if the workspace kept changing while this was retried |
| `DELETE` | `/api/workspaces/{id}` | Owner (shared: Editor) | Delete |
| `PUT` | `/api/workspaces/default` | Viewer | `{ workspaceId }`: the caller's default workspace (null for none); needs sign-in |

## Error groups

See [Error groups](/features/error-groups). Times are ISO 8601; with neither `from` nor `to` the range is the last 24 hours (`to` alone: the 24 hours before it). A caller whose [access policy](/operations/access-policies) filters rows reads groups through it: counts, trends and titles from the occurrences they may read, `q` on that title and the fingerprint, `404` for a group without such an occurrence in the range (a status change: within `Query:MaxRange`).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/errors` | Read | Groups with occurrences in `from`..`to`: `status` (`unresolved`, the default, includes regressed groups and ignores that ran out; `resolved`; `ignored`; `all`), `q` (text in the title, type, culprit or fingerprint), `service`, `environment`, `sort` (`lastSeen`, the default; `firstSeen`; `count`), `limit` (1-200, default 50) → `{ groups, from, to, bucketSeconds, total, counts, truncated }`. Each group: `{ fingerprint, title, type, culprit, source (event\|span), status, regressed, count, events, spans, firstSeen, lastSeen, services, sampleEventId, sampleTraceId, sampleSpanId, trend, resolvedAt, ignoredUntil, regressedAt, statusChangedAt, statusChangedBy }`, `trend` 24 counts over the range; `counts` the groups by status; `truncated` when more than 1000 groups occurred in the range (the most recently seen are read). `statusChangedBy` (who last changed the status) is null for a read key: only signed-in users see names |
| `GET` | `/api/errors/{fingerprint}` | Read | One group over `from`..`to` → `{ group, from, to, bucketSeconds, sampleEvent, sampleSpan }`: `trend` of 60 counts, the latest event (with its exception) and, for span errors, the latest span; `404` for a group never recorded with no occurrence in the range |
| `PUT` | `/api/errors/{fingerprint}/status` | Editor | `{ status, ignoredUntil? }`: `resolved` (an occurrence after now regresses it), `ignored` (for good, or until `ignoredUntil`, in the future) or `unresolved` → `{ fingerprint, status, regressed, resolvedAt, ignoredUntil, regressedAt, statusChangedAt, statusChangedBy }`; a group with occurrences whose row isn't recorded yet (it is recorded as it is seen) is recorded from them first; `404` for a group with no occurrences at all. Audited |

## Pinned events

See [Pinned events](/features/pinned-events).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/pins` | Viewer | Pins, most recently pinned first → `[{ eventId, timestamp, level, message, service, note, pinnedAt, pinnedBy }]` (`message` cut to 500 characters) |
| `GET` | `/api/pins/{eventId}` | Viewer | One pin (same fields; the event itself is `GET /api/events/{id}`) |
| `POST` | `/api/pins` | Editor | Pin a stored event: `{ eventId, note? }` (note up to 2000 characters) → `201` with the pin; `404` if the event isn't stored, `409` if already pinned |
| `DELETE` | `/api/pins/{eventId}` | Editor | Unpin, deleting the copy |

## Query history

The signed-in user's recently run queries; see [Recent queries](/query/#recent-queries). While sign-in is off, one history is shared. `kind` is `events` (a filter), `aggregates` (a `select` query) or `traces` (a span filter).

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/query-history` | Viewer | Your queries, most recently run first → `[{ kind, query, ranAt }]`; `?kind=` (repeatable) narrows them |
| `POST` | `/api/query-history` | Viewer | Record a run: `{ kind, query }` → the entry. A query run again moves to the top; each kind keeps the 50 most recent. `400` unless the query is valid TQL of that kind |
| `DELETE` | `/api/query-history` | Viewer | Clear your history; `?kind=` (repeatable) clears only those kinds → `204` |

## Dashboards

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/dashboards` | Viewer | List dashboards |
| `GET` | `/api/dashboards/{id}` | Viewer | One dashboard with its `variables`, panels and `version` (goes up on every save) |
| `POST` | `/api/dashboards` | Editor | `{ title, timeRange, refreshInterval, variables?, panels: [{ title, query, visualization, width, height, options? }] }`. `variables` ([variables](/features/dashboards-alerts#variables), up to 20, in order) are `[{ name, kind, label?, options?, query?, multi?, includeAll?, default? }]`: `kind` `text`, `list` or `query`; `options` a list's 1 to 100 different values; `query` a query variable's TQL aggregate or metric query (it may name the variables before it); `multi` and `includeAll` for lists and query variables; `default` the value(s) chosen when a link has none (one unless `multi`, a list's among its `options`); saved values (`options`, `default`) up to 200 characters without control characters (a value a query runs with can be up to 1000: see `/api/query`); what a kind doesn't use is dropped. Errors are keyed `variables[0].name`. Panel queries may name only these variables (`{{name}}`). Returned with every field (`options` and `default` empty lists, `label` and `query` null when not set). `visualization` is `chart`, `table`, `value`, `pie`, `bar`, `heatmap`, `gauge` or `map`; `options` (all optional) is `{ donut, orientation, limit, min, max, unit, colors, thresholds: [{ value, color }] }`: `donut` `true` for a ring (`false` is the default, saved as not set), `orientation` `horizontal` or `vertical`, `limit` a whole number from 1 to 50, `max` above `min` (0 when not set), `unit` up to 16 visible characters (no control characters or bidirectional marks and overrides; joiners, as in emoji sequences, are fine), up to 8 `colors` and 10 `thresholds` (ascending, each above the last), each colour a palette name (`blue`, `orange`, `teal`, `yellow`, `pink`, `green`, `purple`, `red`, `gray`) or `#rrggbb`. See [panel types](/features/dashboards-alerts#panel-types). Errors are keyed by path (`panels[0].options.thresholds[1].value`). Options with nothing set are saved, and returned, as `null` |
| `PUT` | `/api/dashboards/{id}` | Editor | Replace a dashboard (same body, plus optional `version`: the `version` the edit started from; `variables` left out keeps the saved ones, `[]` removes them). `409` if it was saved since, so two editors can't overwrite each other (also, with or without `version`, if another save of it committed while this one ran). `403` when a [report](/operations/access-policies#scheduled-reports) that reads more than your access policies let you shows it |
| `DELETE` | `/api/dashboards/{id}` | Editor | Delete |

## Alerts

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/alerts` | Viewer | Rules with their state; a grouped rule's `state.groups` is `{ count, firing, capped }` (null for an ungrouped rule); to Editors, `runAs`: the user name the rule reads as, who last saved it (saving it makes it read as you; null: it reads everything, [Access policies](/operations/access-policies#alert-rules)) |
| `GET` | `/api/alerts/{id}` | Viewer | One rule. An [anomaly rule](/features/dashboards-alerts#anomaly-rules) has `anomaly`: `{ sensitivity, direction, minHistory, minDeviation, baseline: { status, refreshedAt, error, series, ready, readyAt, learnedFrom, shortened, needs } }` (`status`: `pending`, `learning`, `ready`, `none` or `error`; `needs`: the least history it needs now where that is less than `minHistory`, as no more can be read (`Query:MaxRange`, or `Storage:Archive:After` for a rule read under [access policies](/operations/access-policies#archived-data)), else null; `learnedFrom`: the latest start of what its baselines were learned from; `shortened`: a series had more history than `Alerts:Anomaly:MaxRows` rows and its oldest was left out; null for a threshold rule), and `state.lastExpected` (and each group's `lastExpected`) is what its baseline expected at the last evaluation |
| `GET` | `/api/alerts/{id}/anomaly` | Viewer | An anomaly rule's chart from its stored baselines (`400` for a threshold rule): `?group=` a group's id (default the first), `?days=` 1 to 7 (default 3) → `{ window, sensitivity, direction, minDeviation, status, message, historyFrom, readyAt, learnedAt, learnedFrom, groups: [{ id, name }], group, points: { times, values, expected, lower, upper, anomalies }, shortened, capped }` (`learnedFrom`: where the series' baseline was learned from, later than `historyFrom` where its oldest history was left out, `shortened`): one entry per window-wide bucket (by its start, Unix milliseconds); `expected`, `lower` and `upper` null where nothing is expected; `anomalies` true where it deviates (never while learning). Query limits apply |
| `POST` | `/api/alerts/preview` | Editor | Preview an anomaly condition before saving it: `{ query, window, anomaly?, signalIds?, group?, days? }` → the same chart, its baseline learned from the history now (nothing is saved). Query limits apply |
| `GET` | `/api/alerts/{id}/history` | Viewer | The rule's newest history entries (`?limit=`, default 50, at most 200; `?group=` only one group's); a grouped rule's entries carry `groupId` and `groupName`; kinds `fired`, `reminder`, `resolved`, `error`, `test`, `capped`, `removed` |
| `GET` | `/api/alerts/{id}/groups` | Viewer | A grouped rule's groups (at most twice `Alerts:MaxGroupsPerRule`), firing first: `{ id, name, values, status, lastValue, lastSeenAt, firingSince, lastNotifiedAt, muted, lastExpected }` (`lastExpected`: an anomaly rule's expected value at the last evaluation) |
| `POST` | `/api/alerts` | Editor | `{ title, query, operator, threshold, window, interval, suppressFor, muted?, channelIds?, signalIds?, kind?, service?, environment?, anomaly? }`: `kind` is `query` (the default) or `errorGroups`, a rule that fires for [new or regressed error groups](/features/dashboards-alerts#new-or-regressed-error-groups): it takes `title`, `interval`, `muted`, `channelIds` and optionally `service` and `environment` (up to 200 characters each), ignores `query`, `operator`, `threshold`, `window` and `suppressFor`, and refuses `signalIds` and `anomaly`; `anomaly` `{ sensitivity?, direction?, minHistory?, minDeviation? }` (defaults 3, `both`, `14d`, 0) makes a query rule an [anomaly rule](/features/dashboards-alerts#anomaly-rules) (window 1m to 1h; `operator` and `threshold` then optional and unused); `signalIds` (at most 50) narrow the query as in [Signals](#signals); unknown ids are a `400` (`409` if a chosen channel or signal is deleted, or the rule or its channels change, while saving). Rules are returned with `channelIds` and `signalIds`, and `kind`, `service` and `environment` (null for a query rule) |
| `PUT` | `/api/alerts/{id}` | Editor | Replace a rule (same body; same `409`): omitting `channelIds` or `signalIds` clears them |
| `PUT` | `/api/alerts/{id}/muted` | Editor | `{ muted }` |
| `PUT` | `/api/alerts/{id}/groups/{groupId}/muted` | Editor | `{ muted }`: mute or unmute one group of a grouped rule |
| `DELETE` | `/api/alerts/{id}/groups/{groupId}` | Editor | Remove one group of a grouped rule (its state, mute and deliveries; no resolve is sent, a history entry `removed` is recorded): for a group gone for good that would never resolve, such as one firing on no events. It is tracked afresh if the results have it again |
| `DELETE` | `/api/alerts/{id}` | Editor | Delete |
| `POST` | `/api/alerts/{id}/test` | Editor | Send a test notification to the rule's channels |
| `GET` | `/api/alerts/channels` | Viewer | Channels (URL, secret, recipients, plugin instance and the settings below only for Editors). The token is never returned: `hasToken` says whether one is saved; `needsSecret` (`url` or `token`) names the secret (`url` also for a Jira channel without its site) a channel [imported from a template](/features/templates#secrets) still needs before it can deliver |
| `POST` | `/api/alerts/channels` | Editor | `{ name, kind, url?, secret?, recipients?, pluginInstanceId?, token?, severity?, project?, issueType?, labels?, username?, titleTemplate?, bodyTemplate? }`; kinds `email`, `slack`, `teams`, `webhook`, `plugin` (a [plugin](/features/plugins) instance with the `notifier` capability), `pagerduty`, `opsgenie`, `github` and `jira` ([paging and issue channels](/features/dashboards-alerts#paging-and-issue-channels): `token` is the routing key, API key or token; `url` the API address, empty for the default, required for Jira; `severity` the PagerDuty severity or Opsgenie priority; `project` the GitHub `owner/repo` or Jira project key; `issueType` and `username` for Jira; `labels` comma-separated; `titleTemplate` and `bodyTemplate` with placeholders) |
| `PUT` | `/api/alerts/channels/{id}` | Editor | Replace a channel (`token` left out or null keeps the saved one only if the kind and the address it is sent to stay the same: an empty `url` and the service's own address count as the same; otherwise it must be given again) |
| `DELETE` | `/api/alerts/channels/{id}` | Editor | Delete (`409` while rules use it). Under an [access policy](/operations/access-policies#alert-rules), changing or deleting a channel that notifies a rule the caller can't see, or gets [someone else's report](/operations/access-policies#scheduled-reports), is `403`, and a channel's `ruleIds` list only the rules they see |
| `POST` | `/api/alerts/channels/{id}/test` | Editor | Send a test notification → `{ delivered, error }` |

## Templates

Config as code: signals, dashboards, notification channels, alert rules, rollups and scheduled reports as portable JSON templates, without secrets and with references by name. See [Config as code](/features/templates) for the format and how imports match and update.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/templates/export` | Editor | A template bundle (`{ kind: "Bundle", version: 1, signals, dashboards, channels, alerts, rollups, reports }`), sorted by name; `kinds` (comma-separated `signals`, `dashboards`, `channels`, `alerts`, `rollups`, `reports`; default all) picks what it holds. Secrets are left out. `409` if two objects of a kind share a name (`detail` lists them) |
| `POST` | `/api/templates/import` | Editor | The body is one template document (a bundle or a single object) or a JSON array of them. Each object is created or updated by name (ignoring case), all in one transaction → `{ dryRun, createOnly, applied, valid, summary: { create, update, unchanged, skip, invalid, delete }, items: [{ kind, name, action, changes: [{ field, before, after }], warnings, errors }] }`. `dryRun=true` works out and checks everything, then saves nothing; `createOnly=true` skips objects that exist. Never deletes (`delete` is always 0: only the [startup apply](/features/templates#rollups-managed-by-the-startup-apply) deletes managed rollups). The reports it creates or updates read as the caller, as a save makes them ([who a report reads as](/features/templates#scheduled-reports)). `400` if the body isn't valid templates (`errors` by document and path), `413` past 10 MB, `422` with the result if any object is invalid (nothing is saved) |

## HTTP checks

See [HTTP checks](/features/http-checks). Header values are never returned: checks list `headerNames`. Their results are events too, so a caller whose [access policy](/operations/access-policies) filters rows (or hides an attribute of the results) is refused all of these (`403`); `properties` leave out those a policy hides, setting one is `400`, and an update keeps them.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/http-checks` | Viewer | `[{ id, name, url, method, headerNames, body, hasBody, contentType, intervalSeconds, timeoutSeconds, expectedStatus, expectedBody, expectedBodyIsRegex, followRedirects, properties, enabled, createdAt, updatedAt, version, lastRun }]`; `lastRun`: `{ at, success, outcome, statusCode, durationMs, error }` (null before the first run). `body` is null for Viewers |
| `GET` | `/api/http-checks/config` | Viewer | What this server lets checks do: `{ allowedMethods }` (`HttpChecks:AllowedMethods`, in the order `GET`, `HEAD`, `POST`, `PUT`, `PATCH`, `OPTIONS`) |
| `GET` | `/api/http-checks/{id}` | Viewer | One check |
| `POST` | `/api/http-checks` | Editor | `{ name, url, method?, headers?: [{ name, value }], body?, contentType?, intervalSeconds?, timeoutSeconds?, expectedStatus?, expectedBody?, expectedBodyIsRegex?, followRedirects?, properties?: { name: value }, enabled? }` → `201`; defaults `GET`, 60 s, 10 s, `200-299`; a method `HttpChecks:AllowedMethods` doesn't list is refused (`400`, on `method`; an update keeping a saved check's method isn't); at most 200 checks (`409`) |
| `PUT` | `/api/http-checks/{id}` | Editor | Same body, plus `version` (the one the edit started from: `409` if it was saved since). Changing the URL or method clears `lastRun`. `headers` left out or null keeps the saved headers; a header without a `value` keeps its saved value; `enabled` left out keeps it |
| `DELETE` | `/api/http-checks/{id}` | Editor | Delete (its events stay) |
| `POST` | `/api/http-checks/{id}/run` | Editor | Run the saved check now on this node and store its event → `{ at, success, outcome, statusCode, durationMs, error, certificateExpiresInDays }` |

## Scheduled reports

See [Scheduled reports](/features/reports). A report's queries read as its owner, the Editor who last saved it.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/reports` | Viewer | `[{ id, title, kind, dashboardId, dashboardTitle, variables, query, signals, format, cron, intervalMinutes, timeZone, timeRange, schedule, recipients, channels: [ids], enabled, ownerName, createdAt, updatedAt, version, lastRunAt, lastStatus, lastError, nextRunAt, running, sending }]` by title; `running`: it is being made or sent now, `sending`: by hand; `lastStatus` is `sent`, `partial`, `failed` or `skipped` (null before the first run); `recipients` and `lastError` are null for Viewers, and `lastError` doesn't say why to an Editor under other [access policies](/operations/access-policies#scheduled-reports) than the run read through |
| `GET` | `/api/reports/config` | Viewer | `{ emailConfigured, schedulerEnabled, maxReports, maxRows, maxAttachmentBytes, missedRunWindowMinutes, minIntervalMinutes, periods }` |
| `GET` | `/api/reports/{id}` | Viewer | One report |
| `POST` | `/api/reports` | Editor | `{ title, kind: "dashboard" \| "query", dashboardId?, variables?: { name: [values] }, query?, signals?: [ids], format: "pdf" \| "png" \| "csv", cron? \| intervalMinutes?, timeZone?, timeRange, recipients?, channels?: [ids], enabled? }` → `201`, owned by the caller. A dashboard is sent as `pdf` or `png`, a query as `csv` (`query: ""` is every event); exactly one of `cron` (five fields) and `intervalMinutes` (5 to 44640), runs at least 5 minutes apart; `timeZone` an IANA name (default `UTC`); `timeRange` a duration (`24h`, `7d`) or `today`, `previous-day`, `this-week`, `previous-week`, `this-month`, `previous-month`; at least one address or email channel; email must be set up (`Alerts:Email:*`) unless `enabled` is false. At most `Reports:MaxReports` reports (`409`) |
| `PUT` | `/api/reports/{id}` | Editor | Same body, plus `version` (the one the edit started from: `409` if it was saved since); the caller becomes its owner. A changed schedule (or enabling it again) starts from the next slot |
| `DELETE` | `/api/reports/{id}` | Editor | Delete |
| `POST` | `/api/reports/{id}/send` | Editor | Make and send the saved report now (enabled or not) on this node, as its owner, over its range ending now → `{ status, error, at }` (also saved as its latest run; `error` is withheld as `lastError` is); its schedule is unaffected. Closing the connection doesn't stop it; `409` while it is being sent by hand already (its `sending` is true until that ends) |
| `POST` | `/api/reports/preview` | Editor | A report as in `POST /api/reports` (recipients not needed), made now as the caller and neither saved nor sent → `{ fileName, contentType, content (base64), notes, from, to }`; `400` with why it can't be made as its `title` (a PNG too large to draw); `503` if it took longer than `Reports:RunTimeout` |

## Assistant

See [Assistant](/features/assistant). Off until an Admin sets an endpoint and turns it on; while off, the `POST` endpoints are `404` with `code: "assistant_off"`. Each user gets `Assistant:RequestsPerHour` requests to `query`, `explain-query` and `explain` together (`429`, `code: "assistant_rate_limited"`, `retryAfter` in seconds). The endpoint failing is a `502` and not answering in `Assistant:Timeout` (one deadline for every call a request makes) a `504`, with the reason in `title`.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/assistant` | Viewer | `{ enabled, dataSharing }`: whether the assistant is on, and whether events and traces can be explained |
| `POST` | `/api/assistant/query` | Viewer | `{ question, target?, query? }` (`target` `events`, the default: a filter or a `select` query; `spans`: a span filter; `query`: the one in the box, for context) → `{ query, explanation }`. The query parses (the model is asked once more with the parser's error if not); nothing is run. `422` when the model couldn't write one that parses |
| `POST` | `/api/assistant/explain-query` | Viewer | `{ query, target? }` → `{ explanation }`: why the query doesn't parse (sends only the query and the parser's error); `400` if it parses |
| `POST` | `/api/assistant/explain` | Viewer | `{ eventId }` or `{ traceId }` → `{ explanation }`: sends the event or trace, redacted and shortened, to the endpoint (audited as `assistant.explain`). `403` (`code: "data_sharing_off"`) unless data sharing is on; `404` if it isn't stored |
| `GET` | `/api/assistant/settings` | Admin | `{ enabled, provider, baseUrl, model, hasApiKey, dataSharing, defaultAnthropicModel, defaultAnthropicBaseUrl, updatedAt, version }`. The API key is never returned; `version` goes up on every save |
| `PUT` | `/api/assistant/settings` | Admin | `{ enabled?, provider?, baseUrl?, model?, apiKey?, dataSharing?, version? }` (left out: unchanged; `provider` `openai-compatible` or `anthropic`; `apiKey` `""` removes it, else printable ASCII without spaces; `baseUrl` without a user name or `@` in its address). Changing the provider or the URL's scheme, host or port needs the key entered again (or removed). `409` when `version` (the one the edit started from) isn't the saved one, or another save got in first. Audited as `assistant.update` (the URL's host, never the key) |

## Plugins

See [Plugins](/features/plugins). Plugins are installed as folders on each node, never through the API. Secret settings are never returned: instances list `secretsSet`. Each instance's `status` is the answering node's own.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/plugins` | Admin | Looks in the plugins folder again → `{ enabled, path, plugins: [{ id, name, version, description, capabilities, settings: [{ name, label, type, required, default, options, help }], folder }], errors: [{ folder, error }] }` (`path` is null in a [tenant](/operations/tenants)) |
| `GET` | `/api/plugins/notifiers` | Editor | The instances an alert channel can use (their plugin has the `notifier` capability, or isn't installed on this node) → `[{ id, name, pluginName, enabled }]` |
| `GET` | `/api/plugins/instances` | Admin | `{ enabled, leader, instances: [{ id, name, pluginId, pluginName, capabilities, enabled, settings, secretsSet, version, createdAt, updatedAt, usedBy: { outputs, channels }, status }] }`; `status`: `{ state, restarts, lastError, lastErrorAt, startedAt, capabilities, pluginVersion }` (null when this node doesn't run plugins). States: `starting`, `running`, `backoff`, `failed`, `stopped`, `standby` (an input on a node that isn't the leader), `stopping` |
| `POST` | `/api/plugins/instances` | Admin | `{ name, pluginId, settings?, enabled? }` → `201`; settings are checked against the plugin's manifest; at most 50 instances (`409`) |
| `PUT` | `/api/plugins/instances/{id}` | Admin | Same body (`pluginId` can't change). Within `settings`, a secret left out or null keeps its value, `""` removes it; any other setting left out is unset. Leaving `settings` out (or null) keeps them all as saved: they are checked against the manifest again when the plugin is installed, and an instance whose plugin isn't installed (on this node) can only be renamed, enabled or disabled that way. Every change restarts the instance on every node |
| `DELETE` | `/api/plugins/instances/{id}` | Admin | Delete and stop it (`409` while forwarding outputs or alert channels use it) |
| `POST` | `/api/plugins/instances/{id}/restart` | Admin | Restart on every node, also out of `failed` → `204` |

## Tenants

See [Tenants](/operations/tenants). With `Tenants:Enabled`, the console's host (`admin.<base domain>`) serves these endpoints and the web app, and nothing else of this page. No other host has them. Requests but `GET` without an access token need the `X-TellTail-Csrf` header, the sign-in too (all but the SAML assertion consumer, `POST /api/console/saml/acs`). An access token (`tts_…`) acts as the super-admin who made it, less what says `403` below.

| Method | Path | Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/version` | Public | `{ name, version, commit }` |
| `GET` | `/api/auth/state` | Public | `{ enabled, setupRequired, user, console }`, `user` always null; `console` (only on this host): `{ user: { userName, external, twoFactor, twoFactorSetupRequired }, baseDomain, noSuperAdmins, sso, requireTwoFactor }`, `user` null while signed out, `external` true for one who signs in with single sign-on, `twoFactorSetupRequired` true for a session that can only set two-factor sign-in up (and sign out) until it has; `sso`: `[{ displayName, loginUrl }]`, one for each way of [single sign-on](/operations/tenants#single-sign-on) set up (OIDC, then SAML), null without |
| `GET` | `/api/console/oidc/login` | Public | Only with `Tenants:Console:Oidc:Authority`: starts single sign-on (a browser navigation), back at `returnUrl` (a path of the console's; else `/tenants`) once signed in, or at `/login?error=denied` (not in a super-admin group) or `/login?error=failed`; the callback is `Tenants:Console:Oidc:CallbackPath`. Rate limited with the password sign-in: over it, to `/login?error=busy` |
| `GET` | `/api/console/saml/login` | Public | Only with `Tenants:Console:Saml` set up: starts [SAML single sign-on](/operations/tenants#with-saml) (a browser navigation) with a state cookie, back at `returnUrl` (a path of the console's; else `/tenants`) once signed in, or at `/login?error=denied` (not in a super-admin group) or `/login?error=failed`. Over its rate limit, here and at the assertion consumer: `303` to `/login?error=busy` |
| `POST` | `/api/console/saml/acs` | Public | The console's assertion consumer: its identity provider posts `SAMLResponse` here (form, at most 512 KiB). Exempt from the CSRF header; validated against the console's identity provider, entity ID and this URL, then `303` to `/api/console/saml/complete` |
| `GET` | `/api/console/saml/complete` | Public | Finishes the sign-in in the browser that started it (its state cookie), then redirects to `returnUrl` or `/login?error=…` |
| `GET` | `/api/console/saml/metadata` | Public | The console's SAML service provider metadata (XML): its entity ID, assertion consumer URL, its certificate when `Tenants:Console:Saml:CertificateFile` is set |
| `POST` | `/api/console/session` | Public | `{ userName, password }` → `{ userName, external, twoFactor, twoFactorSetupRequired }` and the console's cookie (8 hours); for one with [two-factor sign-in](/operations/tenants#two-factor-sign-in) (or who must set it up again after a moved registry), `{ challenge, expiresInSeconds, recoveryCodeOnly }` and no cookie: send the code next (`recoveryCodeOnly`: only a recovery code will do, their app was left behind by a moved registry). `401`, the same for an unknown name, a wrong password and a locked account; rate limited |
| `POST` | `/api/console/session/two-factor` | Public | `{ challenge, code }`, `code` from the authenticator app or a recovery code → as the password's, with the cookie. `401` for a wrong code (counted toward the lockout), one used already, or a locked account; `400` (`errors.challenge`) once the challenge ran out (5 minutes), signed in already (it signs in once), or the password or two-factor sign-in changed: start again; rate limited |
| `DELETE` | `/api/console/session` | Super-admin | Sign out |
| `GET` | `/api/tenants` | Super-admin | `{ tenants: [tenant], limit }` (most tenants there can be, or null). A tenant: `{ slug, name, url, state, status, error, nextAttemptAt, storageProvider, metadataProvider, createdAt, stateChangedAt, errors, lastErrorAt, overview }`. `state`: `provisioning`, `adopting`, `active`, `disabled`, `deleting`; `status`, on the node that answers: `stopped`, `starting`, `running`, `failed`. `overview`, while running: `{ users, events, storageBytes, eventsPerMinute, lastEventAt }` |
| `POST` | `/api/tenants` | Super-admin | `{ slug, name?, admin: { userName, password } }` → `201` the tenant, running, with that first Admin; `409` for a name that is taken, or at the limit |
| `GET` | `/api/tenants/{slug}` | Super-admin | One tenant |
| `PUT` | `/api/tenants/{slug}` | Super-admin | `{ name }`: the display name |
| `POST` | `/api/tenants/{slug}/disable` | Super-admin | Stop serving it; its data stays → the tenant |
| `POST` | `/api/tenants/{slug}/enable` | Super-admin | Serve it again → the tenant (its `status` says whether it started) |
| `POST` | `/api/tenants/{slug}/admins` | Super-admin | `{ userName, password }`: add an Admin to a running tenant, recorded in its own audit log too; `403` with an access token |
| `DELETE` | `/api/tenants/{slug}` | Super-admin | Remove a disabled tenant and all its data. Needs `?confirm=<slug>`; `409` while it is active, or in scaled mode within two minutes of its disable |
| `GET` | `/api/console/super-admins` | Super-admin | `[{ id, userName, createdAt, external, twoFactor, mustSetUpTwoFactor }]`, `external` true for one made by single sign-on, `twoFactor` for one who signs in with two factors, `mustSetUpTwoFactor` for one whose two-factor sign-in a [moved registry](/operations/migration#metadata-and-the-registry) left behind (they set it up again with a recovery code, or are reset) |
| `POST` | `/api/console/super-admins` | Super-admin | `{ userName, password }` → `201`; `403` with an access token |
| `PUT` | `/api/console/super-admins/{id}/password` | Super-admin | `{ password }`; ends their sessions and access tokens; `403` with an access token; `409` for one who signs in with single sign-on |
| `DELETE` | `/api/console/super-admins/{id}` | Super-admin | Remove one; `409` for the last; `403` with an access token |
| `GET` | `/api/console/two-factor/setup` | Super-admin | A new key for your authenticator app: `{ setupToken, key, uri, qrCode }` (`qrCode`: an SVG image of `uri`, `otpauth://totp/…`; `key`, to type in instead). Nothing is saved until `PUT /api/console/two-factor`; `setupToken` lasts 15 minutes. `403` with an access token, or for one who signs in with single sign-on (OIDC or SAML) |
| `PUT` | `/api/console/two-factor` | Super-admin | `{ setupToken, code, currentCode? }`: turns two-factor sign-in on with the app's current `code`, or replaces your app (then `currentCode`, of the app it replaces or a recovery code, is required) → `{ recoveryCodes }` (10, shown this once) and a new cookie: your sessions, this one too, end. `400` for a wrong code |
| `POST` | `/api/console/two-factor/recovery-codes` | Super-admin | `{ code }` → `{ recoveryCodes }`: 10 new ones; the earlier ones stop working |
| `POST` | `/api/console/two-factor/disable` | Super-admin | `{ code }`: turns your two-factor sign-in off; `409` where `Tenants:Console:RequireTwoFactor` is set |
| `DELETE` | `/api/console/super-admins/{id}/two-factor` | Super-admin | Resets another super-admin's two-factor sign-in (lost app and recovery codes): they sign in with the password alone, or set it up again where it is required. `409` for your own, or one without; `403` with an access token |
| `GET` | `/api/console/tokens` | Super-admin | Your access tokens: `[{ id, name, prefix, createdAt, expiresAt }]` |
| `POST` | `/api/console/tokens` | Super-admin | `{ name, expiresInDays? }` (1 to 365, default 90) → `201 { accessToken, token }` (the only time the token is returned); `403` with an access token, or for one who signs in with single sign-on |
| `DELETE` | `/api/console/tokens/{id}` | Super-admin | Revoke one of your tokens |
| `GET` | `/api/console/audit` | Super-admin | What super-admins did, newest first: `before` (the last id seen), `limit` → `{ entries, next }`, entries as in [the audit log](#settings) |

## Example: script a search

```sh
KEY=tt_...   # an API key with the Read events permission
curl -sG http://localhost:5341/api/events -H "Authorization: Bearer $KEY" \
  --data-urlencode "filter=@Level >= 'Error'" -d limit=50

curl -s http://localhost:5341/api/query -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"query":"select count(*) group by time(1h), @Service","from":"2026-12-02T00:00:00Z"}'
```
