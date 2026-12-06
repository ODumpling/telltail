# HTTP checks

An HTTP check requests a URL on a schedule and records how it went: every run is an event, so uptime, latency and certificate expiry work with searches, [dashboards and alert rules](/features/dashboards-alerts) like any other events.

Open **Checks** in the sidebar. Everyone sees the checks and their latest result; Editors and Admins create, edit, delete and run them. **Run now** runs a check at once (enabled or not), stores its event and shows the result. **Events** opens the check's runs on the Events page (`CheckId = <id>`).

## Settings

| Field | Meaning |
| --- | --- |
| Name | Unique (ignoring case); the events' `CheckName` |
| URL | An absolute `http://` or `https://` URL. User name and password can't be in it: send them in a header. A `#fragment` is dropped. The URL is shown to everyone and written into every event, so keep tokens out of its query string |
| Method | `GET` (default), `HEAD`, `POST`, `PUT`, `PATCH` or `OPTIONS` |
| Headers | Up to 20, such as `Authorization` or `X-Api-Key`. Not those HTTP sets itself (`Host`, `Content-Type`, `Content-Length`, `Connection`, ...). Values are write-only: the API and the page show only the names, and an edit keeps a header's saved value unless you type a new one |
| Body | `POST`, `PUT` and `PATCH` only, up to 16 KiB, with a content type (default `application/json`). Only Editors see it |
| Interval | How often it runs: 10 seconds to 1 day |
| Timeout | From the start of the request to the end of the response: 1 to 60 seconds, and no longer than the interval |
| Expected status | Status codes and ranges, comma-separated: `200-299` (default), `200,204`, `200-399`, `401` |
| Expected body | Optional text the body must contain (case-sensitive), or a regular expression it must match (.NET syntax, 200 ms limit). Only the first 64 KiB of the body is read (decompressed, decoded with the response's charset or UTF-8). Not for `HEAD` |
| Follow redirects | Off (default): a redirect is judged by its own status. On: up to 5 redirects are followed; `303` (and `301`/`302` after a `POST`) continue with `GET`, `307`/`308` keep the method and body. The check's headers go only to the URL's own scheme, host and port |
| Properties | Up to 20 names and text values added to every event (`Team = payments`). Not the names the check sets itself |
| Enabled | Off: the check isn't scheduled, but can still be run by hand |

A server has at most 200 checks.

Each run opens a new connection (so the time includes DNS, connecting and TLS), without a proxy or cookies, and sends `User-Agent: TellTail-HttpCheck/1.0` unless the check sets one. HTTPS certificates are validated as usual; there is no option to skip that.

## Events

Every run is one event:

| Field | Value |
| --- | --- |
| `@Timestamp` | When the run started |
| `@Level` | `Information` when it passed, `Error` when it didn't |
| `@Service` | `telltail.httpcheck` |
| `@Message` | `HTTP check Login API OK: 200 in 84 ms`, or `HTTP check Login API failed (status): Expected status 200-299, got 503.` |
| `CheckId`, `CheckName` | Which check |
| `Url`, `Method` | What was requested (the saved URL, before redirects) |
| `Success` | `true` or `false` |
| `Outcome` | `ok`, or why it failed: `status` (unexpected status code), `body` (the body doesn't contain or match the expected text), `timeout`, `dns` (the name didn't resolve), `connect` (refused, reset or unreachable), `tls` (the handshake failed, e.g. an untrusted or expired certificate or a name mismatch), `blocked` (an address checks may not reach, see below), `redirect` (more than 5, or to a URL that isn't http or https) or `error` |
| `StatusCode` | The final response's status; missing without a response |
| `DurationMs` | Milliseconds from the start of the request to the end of the response, or to the failure |
| `Error` | Why it failed (missing on success). Never the response body |
| `CertificateExpiresInDays` | HTTPS: whole days until the server's certificate expires (negative once it has). Also on runs that failed with `tls` |
| your properties | As set on the check |

The events go through the same pipeline as ingested events without an API key: the global [ingest filters](/ingest/filters) and the default [redaction rules](/ingest/redaction) apply, then they are stored, shown in live tail and [forwarded](/operations/forwarding). A filter that drops them hides the runs (the check still runs and its latest result is still saved). [Retention](/operations/retention) removes old runs like other events.

The **Checks** page shows each check's latest result as saved by the runs: a run saves it when the outcome changes, and otherwise at most once a minute, so the time shown can be up to a minute old. The events have every run.

## Queries and alerts

Every failed run, and one check's failures:

```tql
@Service = 'telltail.httpcheck' and Success = false
CheckName = 'Login API' and Success = false
```

Uptime (%) per check over the time range:

```tql
select avg(if Success = true then 100 else 0) where @Service = 'telltail.httpcheck' group by CheckName
```

Latency over time, and why checks fail:

```tql
select percentile(DurationMs, 95), avg(DurationMs) where CheckName = 'Login API' group by time(5m)
select count(*) where Success = false group by CheckName, Outcome
```

Certificates that expire within 14 days:

```tql
select min(CertificateExpiresInDays) where has(CertificateExpiresInDays) group by CheckName having min(CertificateExpiresInDays) < 14
```

Alert rules (see [Alerts](/features/dashboards-alerts#alerts)):

| To be told when | Query | Condition | Window |
| --- | --- | --- | --- |
| A check fails | `CheckName = 'Login API' and Success = false` | `> 0` | at least the check's interval |
| Every run in 3 minutes fails (1-minute interval) | `CheckName = 'Login API' and Success = false` | `>= 3` | `3m` |
| Any check fails | `@Service = 'telltail.httpcheck' and Success = false` | `> 0` | `5m` |
| It gets slow | `select percentile(DurationMs, 95) where CheckName = 'Login API'` | `> 1000` | `15m` |
| A certificate expires soon | `select min(CertificateExpiresInDays) where CheckName = 'Login API'` | `< 14` | `1d` |
| A check stops running (no events) | `CheckName = 'Login API'` | `< 1` | a few intervals |

Make the window at least as long as the check's interval, or a window can hold no run at all.

## Which addresses checks can reach

The server makes these requests from inside your network, so the address a check connects to is checked against the same kind of policy as [alert webhooks](/features/dashboards-alerts#delivery-and-network-policy), with its own settings (`HttpChecks:*`, see [Configuration](/reference/configuration#http-checks)):

- **Private networks** (`10/8`, `172.16/12`, `192.168/16`, `100.64/10`, `fc00::/7`) are allowed by default, since checking internal services is what checks are for. `HttpChecks:AllowPrivateNetworks=false` blocks them.
- **Loopback** (`127.0.0.0/8`, `::1`) is blocked unless `HttpChecks:AllowLoopback=true`, so a check can't reach services that listen only on the server's own host.
- **Link-local** addresses (including cloud metadata services such as `169.254.169.254`), multicast and other reserved ranges are always blocked, unless listed in `HttpChecks:AllowedNetworks`.
- `HttpChecks:DeniedNetworks` blocks more (for example the networks of your databases).

A URL whose host is an IP address is checked when you save it; a host name is checked against the addresses it resolves to on every connection, redirects included. A blocked run is an event with `Outcome = 'blocked'` and the reason, such as `127.0.0.1 is a loopback address; set HttpChecks:AllowLoopback to allow it.`

Editors can make the server request any address the policy allows and learn the status, timing and whether a body matches. Tighten the settings, or limit who is an Editor, if that is more than you want.

## Clusters

In [scaled mode](/operations/scaling) only the leader runs checks on their schedule, so each run happens once. Checks are read again every `HttpChecks:RefreshInterval` (10 seconds) and at once after a change on the leader. A new or changed check first runs within 5 seconds (or its interval, if shorter), then every interval; when the leader changes, the new one starts its own schedule the same way, and a run the old leader didn't finish isn't made up. **Run now** runs on the node that answers the request. At most `HttpChecks:MaxConcurrency` (16) checks run at once; a check whose last run is still going when it is due again skips that turn. `HttpChecks:Enabled=false` stops the schedule (checks can still be run by hand).

## API

See [HTTP API](/reference/api#http-checks).
