# Browser apps

Web pages can send logs and traces straight to TellTail with a **public API key**: a key made to be embedded in the page, which only sends events, only from the web origins you list, and is rate limited. TellTail answers the browser's CORS checks for it on the HTTP ingest endpoints.

## Public keys

Create one under **Settings › API keys › Create key**, as a **Public (browser)** key, or with the API (`POST /api/apikeys` with `public: true`, see the [API reference](/reference/api#users-and-api-keys)) or the [CLI](/guide/cli) (`telltail apikeys create --title "web shop" --origin https://shop.example.com`).

A public key:

- **only ingests.** It never has the read permission: the read endpoints and live tail refuse it (`403`), even with sign-in off. Elsewhere, as for any API key, it counts for nothing. It is fixed at creation: a public key can't become a secret one, or the other way round.
- **needs one or more allowed origins**, the pages it may be used from (below).
- **is rate limited**, per key and per client address (below), and its request bodies are capped.
- **works over HTTP only**: `POST /v1/logs` and `/v1/traces` (OTLP/HTTP), `/ingest/clef`, `/api/events/raw`, `/api/ingest/json` and `/ingest/gelf`. OTLP/gRPC refuses it, and so do `/v1/metrics`, `/v1development/profiles` and `/ingest/pprof` ([metrics](/features/metrics) and [profiles](/features/profiles) take a secret key). So do the [Kafka](/ingest/kafka) and [object storage](/ingest/object-storage) inputs: they take a secret key.

Everything else works as for other keys: minimum level, applied properties, [redaction](/ingest/redaction), [parsing pipeline](/ingest/pipelines) and [ingest filters](/ingest/filters). Like every key, its token is shown once, when it is created; only a hash is stored.

### Allowed origins

An origin is `scheme://host[:port]`, as the browser's `Origin` header has it: `https://shop.example.com`, `http://localhost:5173`. Matching is exact on the scheme, host and port (the default port, 443 for https and 80 for http, may be left out).

- `https://*.example.com` allows any subdomain of `example.com`, at any depth (`https://app.example.com`, `https://eu.app.example.com`), but not `https://example.com` itself (list it too if you need it) and never a look-alike such as `https://evil-example.com`. The domain after `*.` needs two or more labels: `*.com` is refused.
- **Use a wildcard only on a domain you own all of.** On a domain whose subdomains belong to different owners, a wildcard lets every one of them use your key. TellTail refuses one directly on well-known shared hosting (`github.io`, `gitlab.io`, `vercel.app`, `netlify.app`, `pages.dev`, `workers.dev`, `web.app`, `firebaseapp.com`, `appspot.com`, `herokuapp.com`, `azurewebsites.net`, `azurestaticapps.net`, `cloudfront.net`, `onrender.com`, `fly.dev`, `amplifyapp.com`, `glitch.me`, `ngrok.io`, `ngrok-free.app`, `s3.amazonaws.com`, `blogspot.com`, `app.github.dev`, `r2.dev`, `trycloudflare.com`, `azureedge.net`, `web.core.windows.net`, `surge.sh`, `myshopify.com`, `wixsite.com`, `webflow.io`, `replit.app`) and on common two-label public suffixes (`co.uk`, `org.uk`, `ac.uk`, `gov.uk`, `com.au`, `net.au`, `org.au`, `co.nz`, `co.jp`, `com.br`, `com.cn`, `co.in`, `co.za`, `com.mx`, `com.sg`, `com.hk`, `com.tw`, `com.tr`, `co.kr`, `co.il`), with `400`. That list isn't exhaustive: on any other host shared with other tenants, list your exact origins instead. An exact origin on these hosts (`https://you.github.io`) is fine.
- No bare `*`, paths, query strings, user names or `null` (the origin of sandboxed frames and `file:` pages). International domain names are stored in their ASCII (`xn--`) form.
- Host names must be DNS names: letters, digits and hyphens (a host with `_` is refused), with no trailing dot (`https://example.com.` is refused, and a page served from such a host is refused too). IPv4 and IPv6 (`https://[::1]:8080`) addresses work.
- Up to 50 origins a key.

Change them, and the rate limits, under **Settings › API keys** (**Browser settings** on the key) or with `PUT /api/apikeys/{id}/browser`.

### What a request with a public key gets

| Request | Response |
| --- | --- |
| No `Origin` header (curl, a server, a script) | `403`. A public key is for web pages; use a secret key elsewhere |
| An `Origin` not on the key's list | `403`, without CORS headers (the page can't read it) |
| An allowed origin | Handled as usual, with `Access-Control-Allow-Origin: <origin>` and `Vary: Origin` |
| Over a rate limit | `429` + `Retry-After` (exposed to the page with `Access-Control-Expose-Headers`) |
| A body over `Ingest:Browser:MaxBodyBytes` (1 MiB): sent, or decompressed (gzip), with or without a `Content-Length` | `413`, with the CORS headers |
| More events or spans than `Ingest:QueueCapacity` | `413`, with the CORS headers |
| A read endpoint or live tail | `403` |

`Access-Control-Allow-Credentials` is never sent: cookies play no part in ingest. Secret keys, and requests without a key, never get CORS headers, so a page can't use them.

### Preflight

Browsers ask before sending a request with an `Authorization` or JSON `Content-Type` header: an `OPTIONS` request with `Origin` and `Access-Control-Request-Method`, and no key. TellTail answers it on the HTTP ingest endpoints for any origin an active public key allows: `204` allowing `POST` and the headers `Authorization`, `Content-Type`, `Content-Encoding` and `X-Seq-ApiKey`, cached by the browser for `Ingest:Browser:PreflightMaxAge` (10 minutes). Other origins get `403`. The preflight only lets the browser send the request; the key and its own origins are checked on the request itself.

A new, changed or revoked public key shows in preflight answers at once on the node that saved it (and after a [backup restore](/operations/backup)), and within about 15 seconds on other nodes. Otherwise preflights don't wait on the metadata store once the origins have first been read: they answer from the last ones read while those are read again in the background. If the store can't be read, they keep the last ones (with a warning in the log) and try again 15 seconds later. A request with a public key is always checked against the key as stored.

### Rate limits

Each public key has two limits, in requests a minute:

- **Per key** (`Ingest:Browser:RequestsPerMinute`, default 6000): all clients together.
- **Per client** (`Ingest:Browser:ClientRequestsPerMinute`, default 120): one client address, or for IPv6 the client's whole /64, which one host usually has all of. Clients behind one NAT address share it.

A key can set its own values; left empty, it follows the settings. A request must pass both. Limits are counted on each node. Requests refused for their origin take nothing from the limits.

Behind a reverse proxy, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so TellTail takes the client address from `X-Forwarded-For` (see [Behind a reverse proxy](/guide/install#behind-a-reverse-proxy)). Without it every visitor has the proxy's address, so they all share one client's allowance (120 requests a minute by default).

An OpenTelemetry batch exporter sends about one request every 5 seconds per signal while a page is busy, so the per-client default leaves room for logs and traces from several tabs.

## OpenTelemetry in the browser

The OpenTelemetry JavaScript web SDK exports traces and logs over OTLP/HTTP. Install the packages:

```sh
npm install @opentelemetry/api @opentelemetry/api-logs @opentelemetry/sdk-trace-web @opentelemetry/sdk-logs \
  @opentelemetry/exporter-trace-otlp-http @opentelemetry/exporter-logs-otlp-http @opentelemetry/resources \
  @opentelemetry/semantic-conventions @opentelemetry/instrumentation @opentelemetry/context-zone \
  @opentelemetry/instrumentation-document-load @opentelemetry/instrumentation-fetch
```

Then set them up once, as the page starts (`telemetry.ts`, imported first):

```ts
import { logs } from '@opentelemetry/api-logs'
import { ZoneContextManager } from '@opentelemetry/context-zone'
import { OTLPLogExporter } from '@opentelemetry/exporter-logs-otlp-http'
import { OTLPTraceExporter } from '@opentelemetry/exporter-trace-otlp-http'
import { registerInstrumentations } from '@opentelemetry/instrumentation'
import { DocumentLoadInstrumentation } from '@opentelemetry/instrumentation-document-load'
import { FetchInstrumentation } from '@opentelemetry/instrumentation-fetch'
import { resourceFromAttributes } from '@opentelemetry/resources'
import { BatchLogRecordProcessor, LoggerProvider } from '@opentelemetry/sdk-logs'
import { BatchSpanProcessor, WebTracerProvider } from '@opentelemetry/sdk-trace-web'
import { ATTR_SERVICE_NAME } from '@opentelemetry/semantic-conventions'

const telltail = 'https://telltail.example.com'
// A public key: safe to ship in the page. It only sends events, from the origins it allows.
const headers = { Authorization: 'Bearer tt_...' }

const resource = resourceFromAttributes({
  [ATTR_SERVICE_NAME]: 'web-shop',
  'deployment.environment.name': 'production',
})

const tracerProvider = new WebTracerProvider({
  resource,
  spanProcessors: [new BatchSpanProcessor(new OTLPTraceExporter({ url: `${telltail}/v1/traces`, headers }))],
})
tracerProvider.register({ contextManager: new ZoneContextManager() })

const loggerProvider = new LoggerProvider({
  resource,
  processors: [new BatchLogRecordProcessor(new OTLPLogExporter({ url: `${telltail}/v1/logs`, headers }))],
})
logs.setGlobalLoggerProvider(loggerProvider)

registerInstrumentations({
  instrumentations: [
    new DocumentLoadInstrumentation(),
    new FetchInstrumentation({
      // Don't trace the exports themselves.
      ignoreUrls: [/\/v1\/(traces|logs)$/],
      // Add trace context to your own API's requests (its CORS must allow the traceparent header).
      propagateTraceHeaderCorsUrls: [/^https:\/\/api\.example\.com\//],
    }),
  ],
})
```

**Settings › API keys** shows this snippet, with the server address and (right after creating a key) its token filled in.

Log from the app through the logger:

```ts
import { logs, SeverityNumber } from '@opentelemetry/api-logs'

const logger = logs.getLogger('web-shop')

window.addEventListener('error', (e) =>
  logger.emit({
    severityNumber: SeverityNumber.ERROR,
    severityText: 'ERROR',
    body: 'Unhandled error: {Message}',
    attributes: { Message: e.message, 'exception.stacktrace': e.error?.stack ?? '', Page: location.pathname },
  }),
)
```

Log records map to events as described in [How OTLP maps to events](/ingest/otlp#how-otlp-maps-to-events): the body is the message template, `exception.stacktrace` becomes `@Exception`, and records emitted inside a span carry its trace and span ids, so a trace's waterfall shows them.

The batch processors also export when the page is hidden (a tab switch, navigating away). That last export is an ordinary request, and browsers often cancel it as the page unloads, so the final few seconds of a visit can be lost. For what must arrive (a "page closed" event, a final web vital), send it with `navigator.sendBeacon` (below), which the browser delivers after the page is gone.

### Without headers

`navigator.sendBeacon` and other requests that can't set headers can send the key as the `apiKey` query parameter instead. A plain-text body needs no preflight, and the CLEF endpoint reads its body whatever its content type:

```ts
const url = `${telltail}/ingest/clef?apiKey=tt_...`
const event = { '@t': new Date().toISOString(), '@mt': 'Page hidden after {Seconds} s', Seconds: 42 }
navigator.sendBeacon(url, new Blob([JSON.stringify(event)], { type: 'text/plain' }))
```

The browser still sends `Origin`, so the origin check and rate limits apply as usual.

## Page loads and web vitals

`DocumentLoadInstrumentation` (above) traces each page load: a `documentLoad` span with a `documentFetch` child for the HTML and a `resourceFetch` child per script, stylesheet and image, each with the browser's timing as span events. Find slow loads on the **Traces** page:

```tql
@Name = 'documentLoad' and @Duration > 3000
```

[Core Web Vitals](https://web.dev/articles/vitals) come from the browser as single numbers, so they fit log events best. With the `web-vitals` package (`npm install web-vitals`):

```ts
import { logs, SeverityNumber } from '@opentelemetry/api-logs'
import { onCLS, onFCP, onINP, onLCP, onTTFB, type Metric } from 'web-vitals'

const logger = logs.getLogger('web-vitals')

function report(metric: Metric) {
  logger.emit({
    severityNumber: metric.rating === 'poor' ? SeverityNumber.WARN : SeverityNumber.INFO,
    severityText: metric.rating === 'poor' ? 'WARN' : 'INFO',
    body: 'Web vital {WebVital} was {Value} ({Rating})',
    attributes: {
      WebVital: metric.name, // LCP, INP, CLS, FCP, TTFB
      Value: metric.value, // milliseconds; CLS is a unitless score
      Rating: metric.rating, // good, needs-improvement, poor
      NavigationType: metric.navigationType,
      MetricId: metric.id,
      Page: location.pathname,
    },
  })
}

onCLS(report)
onFCP(report)
onINP(report)
onLCP(report)
onTTFB(report)
```

Every report is one event of the same event type, so they chart and alert like any property:

```tql
select percentile(Value, 75) where WebVital = 'LCP' group by time(1h)
select count(*) where WebVital = 'INP' and Rating = 'poor' group by Page
```

The timed vitals (LCP, FCP, TTFB) can also be spans from the start of the navigation, next to the page load's own:

```ts
import { trace } from '@opentelemetry/api'

const tracer = trace.getTracer('web-vitals')

function reportSpan(metric: Metric) {
  const start = performance.timeOrigin // epoch milliseconds
  tracer
    .startSpan(`web-vital ${metric.name}`, { startTime: start, attributes: { 'web_vital.rating': metric.rating } })
    .end(start + metric.value)
}

onLCP(reportSpan)
```

## Security

- **Anyone can see a public key.** It is in your page's source, so treat it as public from the moment you deploy it. What limits misuse is what the key can do, not secrecy: it can only send events, only to ingest endpoints, never read.
- **Origins stop other web pages, not scripts.** A browser always sends the true `Origin`, so another site can't use your key from its visitors' browsers. A script or server can send any `Origin` header it likes, so the origin list doesn't stop someone who copies the key into their own program. The rate limits and body cap bound how much they can send, and the key's minimum level, [ingest filters](/ingest/filters) and [redaction](/ingest/redaction) apply to whatever arrives.
- **Keep public keys apart.** One public key per app (or per environment) keeps its events identifiable (filter on its applied properties) and lets you revoke one without the others. Never give a browser a secret key: secret keys get no CORS headers, but a key in a page is public whatever its kind.
- **Public keys protect only with `Ingest:RequireApiKey=true`.** It is on by default. Set to `false`, anyone can send events with no key at all, and those requests skip the origin checks, rate limits and body cap, so a public key then guards nothing.
- **Anyone with the key can use up its allowance.** The per-key limit is shared by every client, so someone holding the key can exhaust it from about 50 addresses at the per-client default (6000 ÷ 120), and your real page's requests then get `429` until the minute is over. Set the key's own limits to what your traffic needs, and rotate the key if it happens.
- **Rotate after abuse.** Revoke the key, create a new one with the same origins, and deploy the new token. Events already stored stay.
- **Preflights show which origins have keys.** A preflight carries no key, so it is answered (`204`) for any origin an active public key allows and refused (`403`) for others: anyone can learn whether a given origin has a public key. They learn nothing else (not the key, its limits or its name).
- **Mind what you send.** Page URLs, form values and error messages can hold personal data; redact on the key, or don't send it.
