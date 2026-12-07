# Profiles

TellTail stores continuous profiles next to logs, traces and metrics: CPU time, allocations, memory in use, wall-clock time, or any other sample type a profiler records, per service. The **Profiles** page merges the profiles of a service and time range into a flame graph, and a slow span in a trace links to the profiles taken while it ran.

Profiles arrive two ways:

- **pprof** (`profile.proto`, gzipped or not) posted to `POST /ingest/pprof`: what Go's `runtime/pprof` and `net/http/pprof` write, and what many profilers for other languages can export. See [Sending pprof](#sending-pprof).
- **OpenTelemetry profiles** over OTLP: `POST /v1development/profiles` over HTTP, or the profiles `Export` method on the [gRPC port](/ingest/otlp#otlp-grpc). See [From an OpenTelemetry Collector](#from-an-opentelemetry-collector) and [how OTLP maps to profiles](/ingest/otlp#how-otlp-maps-to-profiles).

Both use an [API key](/ingest/#api-keys) with ingest permission, like every ingest endpoint, and share the ingest queue, request limits and [redaction](/ingest/redaction) with logs and spans.

## Sending pprof

`POST /ingest/pprof` takes one profile as the request body (or as the first file of a `multipart/form-data` body), gzip-compressed or not (`Content-Encoding: gzip` works too). Query parameters say what a pprof file can't:

| Parameter | Meaning |
| --- | --- |
| `service` | The service (`@Service`). Without it, a `service.name` label on the samples, if any |
| `environment` | The environment (`@Environment`) |
| `time` | When the profile started: RFC 3339 or Unix seconds. Default: the profile's own `time_nanos`, else the time received |
| `duration` | How long it ran, in seconds. Default: the profile's own `duration_nanos` |
| `label.<name>` | A label added to every sample, e.g. `label.host=web-1` (a sample's own label of that name wins) |

The response is `200 { "ingested": n }` (rows stored; see [How samples are stored](#how-samples-are-stored)), `400` when the body isn't a valid profile, `413` when it is larger than the request body limit (30 MB by default; also once unzipped) and `415` for another `Content-Encoding`.

### Go, with curl

A Go service that serves `net/http/pprof` can be profiled from outside and the result pushed as is:

```sh
curl -s "http://checkout:6060/debug/pprof/profile?seconds=15" -o cpu.pb.gz
curl -X POST "http://localhost:5341/ingest/pprof?service=checkout&environment=prod&label.host=web-1" \
  -H "Authorization: Bearer $TELLTAIL_KEY" --data-binary @cpu.pb.gz
```

For continuous profiling, loop it (each CPU profile takes its 15 seconds, so they follow each other); the heap profile holds allocations since the process started (`alloc_space`, `alloc_objects`) and what is in use now (`inuse_space`, `inuse_objects`):

```sh
#!/bin/sh
TELLTAIL=http://localhost:5341/ingest/pprof?service=checkout\&label.host=$(hostname)
while true; do
  curl -s "http://localhost:6060/debug/pprof/profile?seconds=15" |
    curl -s -X POST "$TELLTAIL" -H "Authorization: Bearer $TELLTAIL_KEY" --data-binary @- > /dev/null
  curl -s "http://localhost:6060/debug/pprof/heap" |
    curl -s -X POST "$TELLTAIL" -H "Authorization: Bearer $TELLTAIL_KEY" --data-binary @- > /dev/null
done
```

### Go, from the process

Or push from inside the service with `runtime/pprof`:

```go
// pushCPUProfiles profiles the process 15 seconds at a time and sends each profile to TellTail.
func pushCPUProfiles(ctx context.Context, url, key string) {
	for ctx.Err() == nil {
		var buf bytes.Buffer
		if err := pprof.StartCPUProfile(&buf); err != nil {
			return // another profile is running
		}
		select {
		case <-ctx.Done():
		case <-time.After(15 * time.Second):
		}
		pprof.StopCPUProfile()

		req, err := http.NewRequestWithContext(context.WithoutCancel(ctx), http.MethodPost, url, &buf)
		if err != nil {
			return
		}
		req.Header.Set("Authorization", "Bearer "+key)
		if resp, err := http.DefaultClient.Do(req); err == nil {
			resp.Body.Close()
		}
	}
}

// go pushCPUProfiles(ctx, "http://telltail:5341/ingest/pprof?service=checkout", os.Getenv("TELLTAIL_KEY"))
```

To link samples to the spans they ran in, run the work under pprof labels named `trace_id` and `span_id` (the span's ids in lowercase hex):

```go
sc := trace.SpanContextFromContext(ctx)
pprof.Do(ctx, pprof.Labels("trace_id", sc.TraceID().String(), "span_id", sc.SpanID().String()), func(ctx context.Context) {
	handle(ctx)
})
```

### Other languages and agents

Anything that writes pprof `profile.proto` can post it the same way: profilers for Python, Node.js, Ruby, Rust, .NET and the JVM can export pprof, either on demand or every few seconds. Send each profile with the service as a query parameter, and keep the profiles short (10 to 60 seconds) so the time range picks out the right ones. Profilers that emit OpenTelemetry profiles, such as the OpenTelemetry eBPF profiler (which profiles every process on a host without changing them), send them over OTLP directly or through a Collector.

## From an OpenTelemetry Collector

OpenTelemetry profiles are still a development signal: the Collector handles them only with the `service.profilesSupport` feature gate, and the `otlphttp` exporter sends them to `/v1development/profiles`. Add a profiles pipeline:

```yaml
receivers:
  otlp:
    protocols:
      grpc:
      http:

exporters:
  otlphttp/telltail:
    endpoint: http://telltail:5341
    headers:
      Authorization: Bearer ${env:TELLTAIL_KEY}

service:
  pipelines:
    profiles:
      receivers: [otlp]
      exporters: [otlphttp/telltail]
```

```sh
otelcol-contrib --config collector.yaml --feature-gates=service.profilesSupport
```

For gRPC use the `otlp` exporter with `endpoint: telltail:4317`. TellTail speaks the protocol of opentelemetry-proto 1.11.1; see [how OTLP maps to profiles](/ingest/otlp#how-otlp-maps-to-profiles) for what happens when the protocol changes.

## How samples are stored

A profile has one or more sample types, each a type and a unit: `cpu` `nanoseconds`, `samples` `count`, `alloc_space` `bytes` and so on. TellTail stores each sample type apart and adds up the values of a profile's samples with the same stack (and labels, and linked span), so a profile is one row per distinct stack and type.

- **Frames** are function names, root first. A location without a function name is its binary's file name and address (`app.so 0x4f2a10`); inlined functions are frames of their own. Stacks are cut at 1024 frames from the root, and names at 1024 characters.
- **Labels** (string and numeric, numbers as text) are kept with each sample, and redacted like resource attributes. An API key's applied properties are set as labels too. `trace_id` and `span_id` labels holding hex ids are the sample's link to a span instead.
- **Service and environment**: the `service`/`environment` parameters for pprof, the resource's `service.name` and `deployment.environment.name` for OTLP. A sample with neither is listed with no service.
- **Time**: when the profile started and how long it ran. A flame graph reads every profile that overlaps its range (that started up to 5 minutes before it); the series counts a profile at its start.
- Samples with a value of 0 aren't stored.

For in-use memory types (`inuse_space`, `inuse_objects`) each profile is a snapshot, so a range covering several snapshots adds them up: narrow the range to one profile to see what was in use then.

## Profiles page

**Profiles** shows the profiles in the time range (the last hour unless you pick another):

- **Service** picks one service's profiles, or all services'. **Profile type** lists the sample types sent; the page opens on a CPU type when there is one.
- The **series** above the graph shows the values over time, by when each profile started. Drag across it to narrow the range to those profiles.
- The **flame graph** draws the merged call stacks with the root (`total`) at the top and callees below: a frame's width is its total value (itself and what it called), and the gap at a frame's right edge is its self value. Click a frame to zoom into it; **Reset zoom** goes back to the root. Hover over a frame for its total and self values and their share of the whole.
- **Highlight functions** dims every frame whose name doesn't contain the text, and says how much of the total the highlighted frames hold.
- **Top functions** lists the functions with the most self value (time spent in the function itself), with their total value (counted once per stack, so recursion isn't counted twice). Click one to highlight it.

To keep the page fast, a flame graph has at most 2048 frames: smaller call paths are left out and their value counts in their caller's self, and the page says so. Merging reads at most 50,000 distinct stacks (or `Query:MaxRows` when lower), the largest first; the rest count in the root's self.

The service, type and range are kept in the page's URL, so a link opens the same view. Anyone who can sign in can see profiles; a [read API key](/ingest/#api-keys) can call the profile API.

## From a trace

In the [trace view](/features/traces), a span of at least 10 ms with a service has a **View profile** link in its details. It opens the Profiles page over the span's time:

- with the samples linked to the span (by an OTLP sample's link, or `trace_id`/`span_id` labels), when there are any;
- otherwise with the span's service's profiles that overlap the span. A CPU profile usually covers 10 seconds or more, so this shows what the service did around the span, not only for it.

**Clear** drops the span and shows the service's profiles over the same time.

## API

All profile reads take `from` and `to` (within `Query:MaxRange` when set), stop when the request is cancelled, and need a signed-in user or a read API key.

- `GET /api/profiles/types` lists services and types: `{ types: [{ service, type, unit, profiles, total, lastSeen }], truncated }`.
- `GET /api/profiles/flamegraph?type=cpu:nanoseconds&service=checkout` returns the merged tree. `nodes` are in pre-order (a parent before its children, children by name); `name` indexes `names`, and `parent` is the parent node's index (`-1` for the root):

  ```json
  {
    "names": ["total", "main", "parse"],
    "nodes": [
      { "name": 0, "parent": -1, "total": 100, "self": 0 },
      { "name": 1, "parent": 0, "total": 100, "self": 40 },
      { "name": 2, "parent": 1, "total": 60, "self": 60 }
    ],
    "total": 100,
    "truncated": false,
    "functions": [{ "name": 2, "self": 60, "total": 60 }, { "name": 1, "self": 40, "total": 100 }]
  }
  ```

  `maxNodes` (16 to 20000, default 2048) caps the nodes; `traceId` and `spanId` keep only samples linked to them.
- `GET /api/profiles/series` takes the same filter plus `step` (seconds) and returns `{ step, points: [{ time, value }] }`.

See the [HTTP API](/reference/api#events-and-queries) for every parameter.

## Retention

Profile samples have their own age limit under **Settings › Retention** (`profilesDays`; kept forever by default); see [Retention](/operations/retention). **Settings › Storage** counts them apart from events, spans and metrics.
