# Syslog

Network devices and many daemons only speak syslog. TellTail can listen for it directly: RFC 5424 and RFC 3164 (BSD) messages over UDP, TCP and TLS, on ports you choose. It is off until you configure a listener.

::: warning No API key
Syslog has no way to carry an API key, so anyone who can reach a syslog port can send events. Bind it to an internal address (`Address`), keep it behind a firewall or security group, and never expose it to the internet. TLS encrypts the traffic but doesn't authenticate senders.
:::

## Listeners

Each listener is one port with one protocol, configured under `Ingest:Syslog:Listeners:<n>` (read at startup):

```sh
# UDP on 5514, everything at Information and above, tagged as coming from the network.
Ingest__Syslog__Listeners__0__Protocol=Udp
Ingest__Syslog__Listeners__0__Port=5514
Ingest__Syslog__Listeners__0__Properties__source=network

# TCP on 5514, warnings and above only.
Ingest__Syslog__Listeners__1__Protocol=Tcp
Ingest__Syslog__Listeners__1__Port=5514
Ingest__Syslog__Listeners__1__MinimumLevel=Warning

# TLS on 6514 with a PEM certificate and key.
Ingest__Syslog__Listeners__2__Protocol=Tls
Ingest__Syslog__Listeners__2__Port=6514
Ingest__Syslog__Listeners__2__Certificate__Path=/etc/telltail/syslog.crt
Ingest__Syslog__Listeners__2__Certificate__KeyPath=/etc/telltail/syslog.key
```

The same in `appsettings.json`:

```json
{
  "Ingest": {
    "Syslog": {
      "Listeners": [
        { "Protocol": "Udp", "Port": 5514, "Properties": { "source": "network" } },
        { "Protocol": "Tcp", "Port": 5514, "MinimumLevel": "Warning" },
        { "Protocol": "Tls", "Port": 6514, "Certificate": { "Path": "/etc/telltail/syslog.crt", "KeyPath": "/etc/telltail/syslog.key" } }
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
| `Format` | `Auto` | `Auto` (RFC 5424 when the header has version `1` followed by a timestamp or `-`, else RFC 3164), `Rfc5424` (or `5424`) or `Rfc3164` (or `3164`), in any case |
| `TimeZone` | `UTC` | The time zone of timestamps without an offset (RFC 3164's, and ISO 8601 ones without one): an IANA or Windows id such as `Europe/Berlin` |
| `MinimumLevel` | — | Messages below this level are dropped on arrival |
| `Properties:<name>` | — | Added to every event as text, overriding a property of the same name |
| `MaxMessageSize` | `65536` | Longer messages are cut to this many bytes (480 to 1048576) |
| `MaxConnections` | `100` | TCP and TLS: more connections at once are closed on arrival |
| `IdleTimeout` | `01:00:00` | TCP and TLS: a connection that completes no message for this long is closed (at most `49.17:02:47`) |
| `FirstMessageTimeout` | `00:00:30` | TCP and TLS: while more than half of `MaxConnections` are open, a connection that has completed no message this long after it opened (TLS: after its handshake) is closed, so silent connections can't hold every slot. Checked every `FirstMessageTimeout` until its first message; with slots to spare, a quiet connection stays until `IdleTimeout`. `IdleTimeout` when that is shorter |
| `Certificate:Path` | — | TLS: a PFX file, or a PEM certificate when `KeyPath` is set; either may hold the intermediate certificates too. Relative paths resolve against the content root |
| `Certificate:KeyPath` | — | TLS: the PEM private key |
| `Certificate:Password` | — | TLS: the PFX password, or the PEM key's |

Startup fails, naming the setting, when a listener is invalid: an unknown protocol, no port, a port that is already taken, an unknown time zone, a TLS listener without a readable certificate, and so on.

`Ingest:Syslog:MaxBufferedBytes` (64 MiB by default) caps the memory taken by messages received but not yet queued for storage, across listeners; see [Limits and delivery](#limits-and-delivery). It must hold at least one message of each listener's `MaxMessageSize` at its largest once parsed (about 670 KB for 64 KiB), or startup fails.

Use ports above 1023 (`5514`, `6514`) unless the server may bind privileged ports: the Linux service and the Kubernetes chart run unprivileged. The Docker image can bind any port; publish it with its protocol, e.g. `-p 514:5514/udp -p 5514:5514/tcp`. On Windows, open the port in the firewall (the installer opens the HTTP ports only).

## Framing

- **UDP**: one message per datagram (RFC 5426).
- **TCP and TLS**: messages are framed per RFC 6587. A frame that starts with a length and a space (`57 <34>1 2026-...`) is octet-counted, which also allows line feeds inside a message; any other frame ends at a line feed (a carriage return before it is dropped) or a NUL. The choice is made per frame, so a sender may mix them.
- TLS follows RFC 5425 (TLS 1.2 or 1.3, then the same framing as TCP). Client certificates are not requested.

## Mapping

| Syslog | Event | Notes |
| --- | --- | --- |
| Severity (PRI) | `@Level` | See below. Also kept as the `severity` property (`emerg`, `alert`, `crit`, `err`, `warning`, `notice`, `info`, `debug`) |
| Facility (PRI) | `facility` property | `kern`, `user`, `mail`, `daemon`, `auth`, `syslog`, `lpr`, `news`, `uucp`, `cron`, `authpriv`, `ftp`, `ntp`, `audit`, `alert`, `clock`, `local0` to `local7` |
| TIMESTAMP | `@Timestamp` | Missing, unreadable or outside 1970 to 2149-06-06: the time it was received |
| HOSTNAME | `@Resource.host.name` | When the message names no host, the sender's IP address |
| APP-NAME, or the RFC 3164 TAG | `@Service` | |
| PROCID, or the TAG's `[pid]` | `@Resource.process.pid` | |
| MSGID | `msgid` property | |
| STRUCTURED-DATA | `<SD-ID>.<PARAM-NAME>` properties | `[exampleSDID@32473 iut="3"]` is ``exampleSDID@32473.iut`` = `'3'`. A parameter repeated in one message is an array of its values, in order; an element without parameters is `<SD-ID>` = `true`. At most 256 values (and elements without parameters) are kept per message; when more are skipped, `sd.truncated` = `true`. An SD-ID or PARAM-NAME longer than 64 characters makes the structured data malformed: it stays in the message |
| MSG | `@Message`, `@MessageTemplate` | A leading UTF-8 byte order mark is dropped |

`-` (NILVALUE) leaves a field unset. A message without a PRI has level `Information` and no `facility` or `severity`. Invalid UTF-8 becomes `U+FFFD`; so does a NUL character inside a message (stored text can't hold one).

| Severity | Level |
| --- | --- |
| 0 emerg, 1 alert, 2 crit | `Fatal` |
| 3 err | `Error` |
| 4 warning | `Warning` |
| 5 notice, 6 info | `Information` |
| 7 debug | `Debug` |

Structured-data names hold `@` and `.`, so quote them in queries:

```tql
`exampleSDID@32473.iut` = '3' and facility = 'local4'
@Resource.host.name = 'core-sw-1' and @Level = 'Error'
```

### RFC 3164

BSD syslog is loosely specified and devices deviate from it, so it is read leniently:

- `<PRI>Mmm dd hh:mm:ss HOST TAG[pid]: MSG`, where the PRI, hostname, tag and pid may each be missing. The timestamp may also carry a year (`Mmm dd yyyy hh:mm:ss`) and fractional seconds, or be ISO 8601 (`2026-12-05T10:00:00+01:00`).
- The timestamp has no zone: it is read in the listener's `TimeZone` (UTC unless set). Set it to the devices' zone when they log local time.
- Without a year, the timestamp takes the latest of next year, this year and last year that is at most 2 days after the message arrived (`TimeZone` takes care of offsets, so the window only covers clock skew): a December message read in January is last year's, a 1 January message read late on 31 December (a clock ahead) is next year's, and an older message stays in the past (`Feb  5` read on 5 December is this February). A timestamp 2 to 31 days ahead (a clock well ahead, or a device without a clock that booted on `Jan  1`, read in December) takes the time the message arrived instead: neither weeks ahead nor a year back. A 29 February with no leap year that near is not read as a timestamp.
- A word ending in `:` (or `[pid]:`) right after the timestamp is the tag, not the host. An all-digit tag (a sequence number some devices send) is left in the message.
- Network devices often send `HOST: %FACILITY-SEVERITY-MNEMONIC: text` (`router1: %LINK-3-UPDOWN: down`, `fw1: %ASA-6-302013: ...`): a word ending in `:` followed by such a mnemonic (upper-case words joined by `-`, with a severity digit 0 to 7 before the last, ending in `:`) is the host, there is no service, and the message starts at the `%`. Other text starting with `%` (`sudo: %admin ALL`) stays the tag and message.
- In `Auto` format, a message is RFC 5424 only when its header is `<PRI>1 ` followed by a timestamp or `-`; `<13>2 errors found` is RFC 3164 text.
- Anything that can't be read this way is kept as the message, with the defaults above.

## Senders

### rsyslog

RFC 5424 over TCP with octet counting:

```
*.* action(type="omfwd" target="telltail.example.com" port="5514" protocol="tcp"
           TCP_Framing="octet-counted" template="RSYSLOG_SyslogProtocol23Format"
           action.resumeRetryCount="-1" queue.type="LinkedList" queue.size="100000")
```

Over TLS (the CA file is the one that signed TellTail's certificate):

```
global(DefaultNetstreamDriverCAFile="/etc/ssl/certs/telltail-ca.pem")
*.* action(type="omfwd" target="telltail.example.com" port="6514" protocol="tcp"
           StreamDriver="gtls" StreamDriverMode="1" StreamDriverAuthMode="x509/name"
           StreamDriverPermittedPeers="telltail.example.com"
           TCP_Framing="octet-counted" template="RSYSLOG_SyslogProtocol23Format")
```

### syslog-ng

```
destination d_telltail {
  # RFC 5424 with octet counting; transport("tls") with tls(ca-file("/etc/ssl/certs/telltail-ca.pem")) and port(6514) for TLS.
  syslog("telltail.example.com" transport("tcp") port(5514));
};
log { source(s_src); destination(d_telltail); };
```

### Network devices

Routers, switches, firewalls and appliances take a syslog server address, a port and usually a protocol. Most send RFC 3164 over UDP; on an IOS-style CLI:

```
logging host 10.0.0.5 transport udp port 5514
logging trap warnings
```

Point several devices at one listener and tell them apart by `@Resource.host.name`, or give each group its own listener with `Properties` (`site=dc1`).

## TLS

Give a `Tls` listener a certificate its senders trust: a PFX file (`Certificate:Path` + `Certificate:Password`), or a PEM certificate (`Certificate:Path`) with its PEM key (`Certificate:KeyPath`, and `Certificate:Password` if the key is encrypted). The certificate is read at startup; restart the server after replacing it.

Include the intermediate certificates, so senders that trust only the root CA can build the chain: in the PFX, or after the certificate in the PEM file (a "full chain" file). The server certificate is the one with the private key (PFX) or the one matching the key (PEM); of several, one that is no CA certificate and, of those, the one that expires last (so an expired certificate left next to its renewal is not used). The others are sent with it.

## Limits and delivery

- Messages longer than `MaxMessageSize` (64 KiB by default) are cut to it; the rest of the frame is skipped, so the connection carries on.
- Every message goes through the same ingest queue as HTTP ingest, with the listener's minimum level and properties, then the global [parsing pipeline](/ingest/pipelines), the global [ingest filters](/ingest/filters) and the default [redaction](/ingest/redaction) rules (key pipelines, filters and rules don't apply: there is no key).
- Syslog has no acknowledgements. While the ingest queue is full, received messages wait (up to 10000, and up to roughly `Ingest:Syslog:MaxBufferedBytes` of memory, 64 MiB by default, estimated from each parsed message with its properties) and are retried; when that fills too, TCP and TLS connections stop being read (senders buffer or block) and UDP datagrams are dropped. A message counts until it is queued for storage; a TCP or TLS message takes its room before it's parsed (the most it can take, until it's parsed). Not counted: each open TCP or TLS connection's frame buffer, so allow for up to `MaxConnections` × `MaxMessageSize` per listener on top (a buffer grown for a message over 64 KiB is given back once it's read), and the datagram each UDP listener is parsing.
- A TCP or TLS connection that completes no message for `IdleTimeout` (an hour) is closed. While more than half of `MaxConnections` are open, one that has completed no message at all within `FirstMessageTimeout` (30 seconds) is closed too, so silent connections can't hold every slot; with slots to spare, senders that connect early and stay quiet are kept.
- Messages received but not yet queued when the server stops are lost. The server stops listening first.
- Message contents are never written to the server's log.

Metrics (meter `TellTail.Ingest`):

| Metric | Meaning |
| --- | --- |
| `telltail.ingest.syslog.messages.received` | Messages received, by `protocol` (`udp`, `tcp`, `tls`) |
| `telltail.ingest.syslog.messages.truncated` | Messages cut to `MaxMessageSize`, by `protocol` |
| `telltail.ingest.syslog.messages.dropped` | Messages not stored, by `reason`: `filtered` (dropped by an [ingest filter](/ingest/filters)), `queue_full` (UDP while back-pressured), `error`, `shutdown` |
| `telltail.ingest.syslog.connections` | Open TCP and TLS connections, by `protocol` |
| `telltail.ingest.syslog.connections.refused` | Connections closed on arrival (`MaxConnections`), by `protocol` |

## Scaled deployments

Syslog is pushed, so every node runs the configured listeners. Put a UDP and TCP load balancer in front of the nodes (a Kubernetes Service, a cloud network load balancer, HAProxy or nginx `stream`); no stickiness is needed. Load balancers and NAT often hide the sender's address, which TellTail uses as `host.name` when a message names no host: keep it with `externalTrafficPolicy: Local` on Kubernetes, or have devices send their hostname.

In the [Helm chart](/operations/scaling#kubernetes-helm), `syslog.listeners` configures the listeners and exposes them on their own Service, `<release>-syslog`:

```yaml
syslog:
  listeners:
    - protocol: udp
      port: 5514        # container port
      servicePort: 514  # Service port
      properties: { source: network }
    - protocol: tls
      port: 6514
      tlsSecret: telltail-syslog-tls   # kubernetes.io/tls Secret
  service:
    type: LoadBalancer
    externalTrafficPolicy: Local
    loadBalancerSourceRanges: [10.0.0.0/8]
```

A `LoadBalancer` Service with both UDP and TCP ports needs Kubernetes 1.26 or later and a provider that supports mixed protocols.
