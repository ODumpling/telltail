# GELF

GELF is a JSON log format that container log drivers and many logging libraries send. TellTail takes GELF 1.1 over UDP (compressed and chunked), TCP and TLS on ports you choose, and over HTTP at `POST /ingest/gelf`. The UDP, TCP and TLS listeners are off until you configure one; the HTTP endpoint is always on and needs an API key like other ingest.

::: warning No API key on UDP, TCP and TLS
GELF has no way to carry an API key on its UDP, TCP and TLS transports, so anyone who can reach a GELF port can send events. Bind it to an internal address (`Address`), keep it behind a firewall or security group, and never expose it to the internet. TLS encrypts the traffic but doesn't authenticate senders. Use [HTTP](#http) with an API key where senders cross a trust boundary.
:::

## Listeners

Each listener is one port with one protocol, configured under `Ingest:Gelf:Listeners:<n>` (read at startup). `12201` is the usual GELF port:

```sh
# UDP on 12201: plain, GZIP or ZLIB datagrams, chunked or not.
Ingest__Gelf__Listeners__0__Protocol=Udp
Ingest__Gelf__Listeners__0__Port=12201
Ingest__Gelf__Listeners__0__Properties__cluster=prod

# TCP on 12201, warnings and above only.
Ingest__Gelf__Listeners__1__Protocol=Tcp
Ingest__Gelf__Listeners__1__Port=12201
Ingest__Gelf__Listeners__1__MinimumLevel=Warning

# TLS on 12202 with a PEM certificate and key.
Ingest__Gelf__Listeners__2__Protocol=Tls
Ingest__Gelf__Listeners__2__Port=12202
Ingest__Gelf__Listeners__2__Certificate__Path=/etc/telltail/gelf.crt
Ingest__Gelf__Listeners__2__Certificate__KeyPath=/etc/telltail/gelf.key
```

The same in `appsettings.json`:

```json
{
  "Ingest": {
    "Gelf": {
      "Listeners": [
        { "Protocol": "Udp", "Port": 12201, "Properties": { "cluster": "prod" } },
        { "Protocol": "Tcp", "Port": 12201, "MinimumLevel": "Warning" },
        { "Protocol": "Tls", "Port": 12202, "Certificate": { "Path": "/etc/telltail/gelf.crt", "KeyPath": "/etc/telltail/gelf.key" } }
      ]
    }
  }
}
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `Protocol` | `Udp` | `Udp`, `Tcp` or `Tls` |
| `Port` | — | Required. `0` takes any free port (logged at startup) |
| `Address` | — | IP address to listen on; unset is every address, IPv6 and IPv4 |
| `MinimumLevel` | — | Messages below this level are dropped on arrival |
| `Properties:<name>` | — | Added to every event as text, overriding a property of the same name |
| `MaxMessageSize` | `131072` for UDP, 1048576 for TCP and TLS | Larger messages are dropped (counted): decompressed, and for a chunked UDP message also its chunks together (1024 to 8388608). Lower for UDP, as anyone who reaches the port can send a small compressed datagram that expands to it |
| `MaxConnections` | `100` | TCP and TLS: more connections at once are closed on arrival |
| `IdleTimeout` | `01:00:00` | TCP and TLS: a connection that completes no message for this long is closed (at most `49.17:02:47`) |
| `FirstMessageTimeout` | `00:00:30` | TCP and TLS: while more than half of `MaxConnections` are open, a connection that has completed no message this long after it opened (TLS: after its handshake) is closed, so silent connections can't hold every slot. With slots to spare, a quiet connection stays until `IdleTimeout` |
| `Certificate:Path` | — | TLS: a PFX file, or a PEM certificate when `KeyPath` is set; either may hold the intermediate certificates too. Relative paths resolve against the content root |
| `Certificate:KeyPath` | — | TLS: the PEM private key |
| `Certificate:Password` | — | TLS: the PFX password, or the PEM key's |

Two settings apply to all GELF listeners:

- `Ingest:Gelf:MaxBufferedBytes` (64 MiB by default) caps the memory taken by messages received but not yet queued for storage, across the GELF listeners; syslog has a budget of its own. It must hold at least one message of each listener's `MaxMessageSize` at its largest once parsed (about 1.8 MB for 128 KiB and 13.7 MB for 1 MiB; raise it to about 109 MB for 8 MiB), or startup fails. See [Limits and delivery](#limits-and-delivery).
- `Ingest:Gelf:HttpMaxMessageSize` (1 MiB) is the largest message `POST /ingest/gelf` takes.

Startup fails, naming the setting, when a listener is invalid: an unknown protocol, no port, a port that is already taken, a TLS listener without a readable certificate, and so on. TCP and TLS listeners behave like [syslog's](/ingest/syslog#limits-and-delivery) (connection limit, idle and first-message timeouts, back-pressure), and TLS certificates are loaded the same way ([TLS](/ingest/syslog#tls)).

## Transports

- **UDP**: one message per datagram, uncompressed JSON or compressed with GZIP or ZLIB (told apart by their first bytes). A message too large for one datagram is sent in chunks: each starts with `1e 0f`, an 8-byte message id, its sequence number and the number of chunks (at most 128). Chunks may arrive in any order; a message whose chunks haven't all arrived within 5 seconds of its first is dropped. Chunks of one message are told apart from other senders' by the sender's address.
- **TCP and TLS**: uncompressed messages, each ending with a NUL byte (`\0`). A line feed or carriage return before or after the NUL is ignored. A message larger than `MaxMessageSize` is dropped and the rest of it skipped, so the connection carries on. TLS 1.2 or 1.3; client certificates are not requested.
- **HTTP**: see [below](#http).

## Mapping

| GELF field | Event | Notes |
| --- | --- | --- |
| `short_message` | `@Message`, `@MessageTemplate` | Required: a message without one is dropped (counted) |
| `full_message` | `full_message` property | Often a stack trace or the full text of a long message |
| `timestamp` | `@Timestamp` | Seconds since the epoch, with a fraction (`1765022400.123`). Also a numeric or ISO 8601 string. Missing, unreadable or outside 1970 to 2149-06-06: the time it was received |
| `level` | `@Level` | A syslog severity, mapped as for [syslog](/ingest/syslog#mapping) (0–2 `Fatal`, 3 `Error`, 4 `Warning`, 5–6 `Information`, 7 `Debug`), with its name kept as the `severity` property (`err`, `info`, ...). Also a numeric string (`"3"`) or a whole number written with a fraction (`3.0`); above 7 is `Debug`, below 0 `Fatal`. A level name (`"error"`) is normalized like any other level. Missing or `null`: `Information`. Anything else (`3.5`, a name TellTail doesn't know, a number of more than 20 characters, `true`, an object or an array) is `Information`, with the value as sent, cut to 64 characters, in the `gelf.level` property |
| `host` | `@Resource.host.name` | Missing (UDP, TCP, TLS): the sender's IP address |
| `_<name>` (additional fields) | `<name>` property | Typed as sent: strings, numbers, booleans (and arrays or objects, which the spec doesn't define). `_id` is skipped, as the spec asks |
| `_service`, `_application_name`, `_app`, `_container_name` | `@Service` | The first of these, in this order, that is non-empty text. The field stays a property too |
| `facility`, `line`, `file` | properties of those names | Deprecated in GELF 1.1, kept as sent |
| `version` | — | Not checked: senders write it in different ways (`"1.1"`, `1.1`, `"1"`), and a message isn't dropped for it |
| Other fields (not `_`-prefixed, not in the spec) | properties of those names | An additional field of the same name wins; the spec's fields win over both |

A message that isn't a JSON object, or nests deeper than 16 levels, is dropped as invalid. Invalid UTF-8 and lone surrogates make it invalid too; a NUL character in the message, host or service becomes `U+FFFD`. At most 256 additional (and other) fields are kept per message, and a field whose name is longer than 128 characters is skipped; when any are skipped, `gelf.truncated` = `true`.

Numbers are stored like [other formats'](/ingest/#numbers).

```tql
container_name = 'web-1' and @Level = 'Error'
@Resource.host.name = 'node-7' and image_name like 'nginx%'
```

## Senders

### Container log drivers

The container engine's GELF log driver sends each line a container writes to stdout or stderr as one message: stdout at level 6 (`Information`), stderr at level 3 (`Error`). Per container, on the engine's `run` command:

```sh
--log-driver gelf --log-opt gelf-address=udp://telltail.example.com:12201
```

For every container, in the engine's daemon configuration:

```json
{
  "log-driver": "gelf",
  "log-opts": { "gelf-address": "udp://telltail.example.com:12201", "tag": "{{.Name}}" }
}
```

In a compose file:

```yaml
services:
  web:
    logging:
      driver: gelf
      options:
        gelf-address: "tcp://telltail.example.com:12201"
```

The driver compresses UDP messages with GZIP by default (`gelf-compression-type`: `gzip`, `zlib` or `none`) and chunks large ones; both are read. Use `tcp://` where messages must not be lost to a full network or a restart (UDP has no delivery guarantee), with a TCP listener. What it sends, and where it lands:

| Driver field | Event |
| --- | --- |
| `host` (the engine's host name) | `@Resource.host.name` |
| `short_message` (the line) | `@Message` |
| `level` (6 stdout, 3 stderr) | `@Level` (`Information`, `Error`), `severity` |
| `_container_name` | `@Service`, and the `container_name` property |
| `_container_id`, `_image_name`, `_image_id`, `_command`, `_created`, `_tag` | `container_id`, `image_name`, `image_id`, `command`, `created`, `tag` properties |
| `labels` and `env` log options, `--log-opt tag=...` | Properties of those names |

To name the service yourself, add a label and log it: with `--label service=billing --log-opt labels=service`, the driver sends `_service`, which wins over `_container_name`.

### Logging libraries

GELF appenders for most languages send to a UDP, TCP or HTTP address; point them at a listener (or at `POST /ingest/gelf`). Fields they add with a leading `_` become properties; set `_service` (or `_application_name`) to name the service.

## HTTP

`POST /ingest/gelf` takes one GELF message per request, with an [API key](/ingest/#api-keys) like other ingest: its minimum level, applied properties and redaction rules apply. The body may be compressed: `Content-Encoding: gzip` or `deflate`, or a GZIP or ZLIB body without the header.

```sh
curl -X POST https://telltail.example.com/ingest/gelf \
  -H "Authorization: Bearer $TELLTAIL_API_KEY" \
  -H "Content-Type: application/json" \
  -d '{"version":"1.1","host":"web-1","short_message":"Order placed","level":6,"_service":"shop","_order_id":4711}'
```

| Response | Meaning |
| --- | --- |
| `202` | Stored (or below the key's minimum level) |
| `400` | Not a valid GELF message, or broken compressed data |
| `401` / `403` | No key, or a key without ingest permission (while `Ingest:RequireApiKey` is `true`) |
| `413` | Larger than `Ingest:Gelf:HttpMaxMessageSize` (1 MiB), decompressed |
| `415` | Another `Content-Encoding` |
| `429` / `503` | The ingest queue is full or an ingest rate limit is used up, or the server is stopping ([back-pressure](/ingest/#delivery-and-back-pressure)) |

## Limits and delivery

- Messages larger than `MaxMessageSize` (128 KiB for UDP, 1 MiB for TCP and TLS by default), decompressed or reassembled, are dropped, not cut: a cut message is no valid JSON. Decompression stops at the limit, so a small compressed datagram can't expand without bound. The guard is per message only: a stream of small datagrams that each expand to `MaxMessageSize` is held back by `Ingest:Gelf:MaxBufferedBytes` while it waits (UDP datagrams past it are dropped), and once queued for storage by the ingest queue, which is bounded by its count of events (`Ingest:QueueCapacity`, 50000), not their size. So the UDP limit is low by default; raise it only on a port that only trusted senders reach.
- Chunked UDP messages: up to 128 chunks, complete within 5 seconds. Each UDP listener reassembles at most 1000 incomplete messages and 32 MiB of chunks at once, and one sender (address) at most a quarter of each. A chunk that doesn't fit drops the oldest incomplete message, the sender's own first while it is past its share, so one sender can't keep others out (counted as `incomplete`); a chunk that can't fit even then is ignored (counted). Up to 4096 completed or dropped messages are remembered for 5 seconds apart from these, so their late chunks are ignored. This memory is outside `MaxBufferedBytes`.
- Every message goes through the same ingest queue as HTTP ingest, with the listener's minimum level and properties, then the global [parsing pipeline](/ingest/pipelines), the global [ingest filters](/ingest/filters) and the default [redaction](/ingest/redaction) rules (key pipelines, filters and rules don't apply: there is no key).
- UDP, TCP and TLS have no acknowledgements. While the ingest queue is full, received messages wait (up to 10000, and up to roughly `Ingest:Gelf:MaxBufferedBytes` of memory, estimated from each parsed message) and are retried; when that fills too, TCP and TLS connections stop being read (senders buffer or block) and UDP datagrams are dropped. A TCP or TLS message takes its room before it's parsed (the most it can take, until it's parsed), so what is outside the budget is each open connection's frame buffer (up to `MaxMessageSize`; a buffer grown for a message over 64 KiB is given back once it's read), the datagram each UDP listener is parsing, and chunk reassembly.
- Messages received but not yet queued when the server stops are lost. The server stops listening first.
- Message contents are never written to the server's log.

Metrics (meter `TellTail.Ingest`):

| Metric | Meaning |
| --- | --- |
| `telltail.ingest.gelf.messages.received` | Messages received over UDP, TCP or TLS (a chunked one once all its chunks are in, or when it is dropped incomplete or too large), by `protocol` (`udp`, `tcp`, `tls`) |
| `telltail.ingest.gelf.messages.dropped` | Messages not stored, by `reason`: `filtered` (dropped by an [ingest filter](/ingest/filters)), `invalid` (not GELF, or broken compressed data), `too_large`, `incomplete` (chunks missing after 5 seconds, or the oldest dropped to make room), `queue_full` (UDP while back-pressured), `error`, `shutdown` |
| `telltail.ingest.gelf.chunks.dropped` | UDP chunks ignored, by `reason`: `duplicate` (also late chunks of a message already complete or dropped), `invalid` (a malformed chunk header), `full` (no room even with every other message dropped) |
| `telltail.ingest.gelf.connections` | Open TCP and TLS connections, by `protocol` |
| `telltail.ingest.gelf.connections.refused` | Connections closed on arrival (`MaxConnections`), by `protocol` |

`POST /ingest/gelf` is counted by the general ingest metrics, like CLEF and OTLP.

## Scaled deployments

Every node runs the configured listeners. Put a UDP and TCP load balancer in front of them (a Kubernetes Service, a cloud network load balancer, HAProxy or nginx `stream`). All chunks of a chunked UDP message must reach the same node: balancers that keep a sender's flow (its address and port) on one node, as Kubernetes Services and most network load balancers do, are fine; one that spreads single datagrams round-robin breaks chunked messages (they are dropped as `incomplete`). Use TCP where in doubt. Load balancers and NAT may hide the sender's address, which is the host of messages without `host`; the container log driver always sends one.

In the [Helm chart](/operations/scaling#kubernetes-helm), `gelf.listeners` configures the listeners and exposes them on their own Service, `<release>-gelf`:

```yaml
gelf:
  listeners:
    - protocol: udp
      port: 12201
      properties: { cluster: prod }
    - protocol: tcp
      port: 12201
    - protocol: tls
      port: 12202
      tlsSecret: telltail-gelf-tls   # kubernetes.io/tls Secret
  service:
    type: LoadBalancer
    loadBalancerSourceRanges: [10.0.0.0/8]
  maxBufferedBytes: 134217728   # optional: Ingest:Gelf:MaxBufferedBytes (8 MiB messages need about 109 MB)
```

A `LoadBalancer` Service with both UDP and TCP ports needs Kubernetes 1.26 or later and a provider that supports mixed protocols. `POST /ingest/gelf` goes through the chart's main Service and Ingress like other HTTP ingest.
