# Event forwarding

Forwarding sends a copy of the events TellTail stores to other servers: a disaster-recovery copy, a central server that collects from several sites, or a long-term archive. Each destination is an **output**, set up by Admins under **Settings › Forwarding**.

## Outputs

| Setting | Meaning |
| --- | --- |
| **Name** | Unique; tags the output's [metrics](#metrics) |
| **Kind** | `clef`: newline-delimited CLEF, as CLEF ingest endpoints take it. `otlp`: OTLP/HTTP logs, binary protobuf. `plugin`: batches of CLEF objects sent to a [plugin](/features/plugins) instance with the `output` capability, chosen instead of a URL and key |
| **URL** | Where requests are POSTed (`http://` or `https://`). A URL with no path gets the kind's usual one: `/ingest/clef` for CLEF, `/v1/logs` for OTLP. Otherwise it is used exactly as given |
| **API key** | Optional, sent with every request. Write-only: it is never shown again, and saving without a new one keeps it |
| **API key header** | Where the key goes. Empty: `Authorization: Bearer <key>` (a key that already has a scheme, such as `Basic …`, is sent as given). Or a header name, such as `X-Api-Key`, that gets the key as is |
| **Filter** | Optional [TQL filter](/query/reference): only events that match it are forwarded. Empty forwards every event |
| **Enabled** | A disabled output queues nothing and sends nothing; events queued before it was disabled wait until it is enabled again |

**Test** sends one made-up event (`Test event from TellTail forwarding output <name>`, service `telltail`) straight to the output as saved, enabled or not and whatever its filter, and shows the response. There can be at most 20 outputs.

The table shows each output's queue, the age of its oldest queued event, the last successful delivery and the last error. These are the node's that answered (see [Scaled mode](#scaled-mode)).

## What is forwarded

Forwarding sends **log events only**, never spans, exactly as they were stored: after the minimum level, applied properties, [parsing pipelines](/ingest/pipelines), [ingest filters](/ingest/filters) and [redaction](/ingest/redaction). An event that ingest filters drop, or a property that redaction masks or drops, is never forwarded. Events from every ingest format are forwarded, the syslog and GELF listeners included. Events stored before an output was created aren't sent to it.

An output's filter is tested on each event as it is queued, with the same semantics as a search on the Events page. If a saved filter stops compiling (after an upgrade, say), the output **forwards nothing** until it is fixed: sending events the filter was meant to keep out is worse than sending none. The output is marked in the table, the server logs a warning, and the events are counted as dropped (`filter_error`).

### Formats

- **CLEF**: `@t`, `@mt`, `@m` (left out for a [message template](/features/log-patterns) that came without its message and properties, so the receiver reads it as a template), `@l`, `@x`, `@i`, `@tr` and `@sp`, plus every property; the service, environment and resource are added as `Service`, `Environment` and `Resource` properties (unless an event has properties of those names). `Content-Type: application/vnd.serilog.clef`.
- **OTLP**: one `ResourceLogs` per resource, with `service.name` and `deployment.environment.name` taken from the event's service and environment when the resource doesn't have them. In each log record the timestamp is `time_unix_nano`, the ingest time `observed_time_unix_nano`, the level the severity number and text, the message a string body, the properties attributes (whole numbers as ints, objects as key/value lists), the template the `{OriginalFormat}` attribute (when it differs from the message, or came without its message and properties), the exception `exception.stacktrace` and the trace and span ids bytes. `Content-Type: application/x-protobuf`.

TellTail's own CLEF and OTLP ingest read either format back, so TellTail to TellTail works with either kind. The copy matches the original except that:

- neither format carries the event's id or ingest time: the receiver gives each event a new id and its own ingest time, so it can't tell a duplicate (see [at-least-once](#delivery)) from a new event;
- with OTLP, a whole number too large for a 64-bit integer arrives as a floating-point number, and the resource gets `service.name` (and `deployment.environment.name`) when the event has a service (or environment).

## Delivery

Each output has a **queue on disk** on every node, under `<Storage:DataPath>/forwarding/<output id>`. Committed events are handed to the queues off the ingest path, so forwarding never slows ingest or makes it fail. A sender per output posts from its queue in order, up to `Forwarding:MaxBatchEvents` events and `Forwarding:MaxBatchBytes` bytes per request, and removes events only once the output accepted them (any `2xx`).

- **Retries:** a failed request (network error, timeout, `5xx`, `429`, other `4xx` such as a wrong key, or a redirect, which isn't followed) is retried after `Forwarding:RetryDelay`, doubling with each failure, with jitter, up to `Forwarding:MaxRetryDelay`. A `429` or `503` with `Retry-After` waits that long when it is longer than the back-off (up to `MaxRetryDelay`); a shorter one, `Retry-After: 0` included, doesn't shorten the back-off. Saving the output retries at once, also when it is saved while a request is under way, so fixing a wrong URL or key takes effect immediately. Nothing is dropped while an output is down; its queue grows instead.
- **Too large:** on `413`, the sender halves the number of events per request until the receiver accepts them; a single event the receiver still refuses is dropped and counted (`rejected`).
- **Refused for good:** a [plugin output](/features/plugins) that answers a batch with an error whose `data.retry` is `false` has the whole batch dropped and counted (`rejected`), so one batch it can never take doesn't hold up the rest.
- **At-least-once:** queued events survive restarts and crashes. After a crash, events sent just before it may be sent again, so the receiver can see duplicates. A record torn by the crash is skipped (`damaged`). Events are handed to the queues in memory just after they are stored: if the process crashes (or is killed) in that moment, events it had just stored are kept on this server but never forwarded. A normal shutdown queues them first.
- **Queue limit:** each output's queue takes about `Forwarding:MaxQueueBytes` of disk on a node (256 MiB by default, at least 1 MiB). When an output is down long enough to fill it, the oldest queued events are dropped to make room and counted (`queue_full`). The queue is made of segment files (an eighth of the limit each, at most 16 MiB) and whole segments are dropped after each write, so it can exceed the limit by about one segment plus one write. Events are also dropped (`queue_full`) when more than 100,000 events wait to be written to the queues, if ingest outpaces writing to them for long, rather than slowing ingest down; these are counted for every enabled output, whether or not its filter would have kept them.
- Deleting an output deletes its queues and the events still in them. A queue whose files are still in use is deleted at a later refresh.

Changing an output's URL, kind or key applies to the events already queued, which go to the output as it is when they are sent.

## Scaled mode

In [scaled mode](/operations/scaling#scaled-mode) every node forwards the events **it ingested itself**, from its own queues; nodes don't coordinate. Outputs are kept in the shared metadata store, and each node reads them every 10 seconds (and at once after a change made through it), so a new output starts on every node within seconds, and a deleted output's queues are deleted on each node.

A node's queues live in its own data folder: give nodes persistent storage if their queued events must survive the node itself, since events still queued on a node whose disk is lost are lost with it. The status shown in Settings is the answering node's; use the [metrics](#metrics), tagged by node, for the whole picture. `Forwarding:Enabled=false` turns forwarding off on one node.

## Example: TellTail to TellTail

On the receiving server, create an API key with ingest permission. On the sending server, add an output:

- **Kind** `clef`, **URL** `https://central.example.com` (sent to `https://central.example.com/ingest/clef`)
- **API key** the receiving server's key (sent as `Authorization: Bearer <key>`)
- **Filter**, for example, `@Level >= 'Warning'` to send only warnings and errors

Press **Test**, then check the receiving server's Events page for the test event. With `otlp` and the same URL, events go to `/v1/logs` instead.

## Metrics

Meter `TellTail.Forwarding`, every instrument tagged `output` (the output's name):

| Metric | Meaning |
| --- | --- |
| `telltail.forwarding.events.sent` | Events an output accepted |
| `telltail.forwarding.requests.failed` | Requests that failed and will be retried |
| `telltail.forwarding.events.dropped` | Events not forwarded, by `reason`: `queue_full` (the queue's size limit, or ingest outpacing the queues: counted before the output's filter), `rejected` (`413` for a single event, or a batch a [plugin output](/features/plugins) refused with `retry: false`), `filter_error` (the filter doesn't compile, or failed on the event), `error` (the queue couldn't be written or read) and `damaged` (a record torn by a crash) |
| `telltail.forwarding.queue.bytes` | Disk space of the output's queue on this node |
| `telltail.forwarding.queue.events` | Events queued on this node and not yet accepted |
| `telltail.forwarding.lag` | Age in seconds of the oldest queued event on this node (0 when the queue is empty) |

Alert on `telltail.forwarding.lag` growing, or on `telltail.forwarding.events.dropped`.

## Security

- Only Admins see or change outputs, and every change and test is [audit-logged](/operations/security#audit-log) (`forwarding.create`, `forwarding.update`, `forwarding.delete`, `forwarding.test`) with the names of the changed settings, never the URL, key or filter.
- The server makes the requests, to whatever URL an Admin saves, private and loopback addresses included: an Admin can make it send events to any address it can reach. Redirects aren't followed, so a receiver can't send the API key elsewhere. Use `https://` URLs for outputs across networks you don't control.
- Error messages in the status and logs are status lines and network errors only, never response bodies or the key.
- The API key is stored in the metadata store like other server settings, and never returned by the API.

## Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `Forwarding:Enabled` | `true` | This node forwards events |
| `Forwarding:MaxQueueBytes` | `268435456` | Most disk space per output's queue on a node (at least 1 MiB) |
| `Forwarding:MaxBatchEvents` | `1000` | Most events per request |
| `Forwarding:MaxBatchBytes` | `4194304` | Most event bytes per request |
| `Forwarding:RequestTimeout` | `00:00:30` | Timeout per request |
| `Forwarding:RetryDelay` | `00:00:01` | First retry delay (more than zero) |
| `Forwarding:MaxRetryDelay` | `00:05:00` | Longest retry delay |

See the [configuration reference](/reference/configuration#forwarding).

## API

`/api/forwarding/outputs` (Admin): see the [API reference](/reference/api#forwarding).
