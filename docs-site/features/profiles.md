# Profiles

TellTail stores continuous profiles next to logs, traces and metrics: CPU time, allocations, memory in use, wall-clock time, or any other sample type a profiler records, per service. The **Profiles** page merges the profiles of a service and time range into a flame graph, and a slow span in a trace links to the profiles taken while it ran.

Profiles arrive two ways:

- **pprof** (`profile.proto`, gzipped or not) posted to `POST /ingest/pprof`: what Go's `runtime/pprof` and `net/http/pprof` write, and what many profilers for other languages can export. See [Sending pprof](#sending-pprof).
- **OpenTelemetry profiles** over OTLP: `POST /v1development/profiles` over HTTP, or the profiles `Export` method on the [gRPC port](/ingest/otlp#otlp-grpc). See [From an OpenTelemetry Collector](#from-an-opentelemetry-collector) and [how OTLP maps to profiles](/ingest/otlp#how-otlp-maps-to-profiles).

Both use an [API key](/ingest/#api-keys) with ingest permission, like every ingest endpoint, and share the ingest queue, request limits and [redaction](/ingest/redaction) with logs and spans. A [public (browser) key](/ingest/browser) is refused: send profiles with a secret key.

## Sending pprof

`POST /ingest/pprof` takes one profile as the request body (or as the first file of a `multipart/form-data` body), gzip-compressed or not (`Content-Encoding: gzip` works too). Query parameters say what a pprof file can't:

| Parameter | Meaning |
| --- | --- |
| `service` | The service (`@Service`). Without it, a `service.name` label on the samples, if any |
| `environment` | The environment (`@Environment`) |
| `time` | When the profile started: RFC 3339 or Unix seconds. Default: the profile's own `time_nanos`, else the time received |
| `duration` | How long it ran, in seconds. Default: the profile's own `duration_nanos` |
| `label.<name>` | A label added to every sample, e.g. `label.host=web-1` (a sample's own label of that name wins) |

The response is `200 { "ingested": n, "dropped": d }` (rows stored, and samples dropped for a value that is negative or past 2^53; see [How samples are stored](#how-samples-are-stored)), `400` when the body isn't a valid profile (or a parameter holds a NUL character, a sample type or unit is longer than 256 characters, or a stack's values add up past 2^53), `413` when it is larger than the request body limit (30 MB by default; also once unzipped) or [expands past what a request may store](#limits), and `415` for another `Content-Encoding`.

### Go, with curl

A Go service that serves `net/http/pprof` can be profiled from outside and the result pushed as is:

```sh
curl -s "http://checkout:6060/debug/pprof/profile?seconds=15" -o cpu.pb.gz
curl -X POST "http://localhost:5341/ingest/pprof?service=checkout&environment=prod&label.host=web-1" \
  -H "Authorization: Bearer $TELLTAIL_KEY" --data-binary @cpu.pb.gz
```

For continuous profiling, loop it (each CPU profile takes its 15 seconds, so they follow each other). For memory, `/debug/pprof/allocs?seconds=15` gives the allocations made in those 15 seconds (`alloc_space`, `alloc_objects`, a delta like a CPU profile) alongside what is in use at the end (`inuse_space`, `inuse_objects`). Don't loop `/debug/pprof/heap` for allocations: its `alloc_*` values count everything since the process started, so each profile repeats all the ones before it and a range adds them up again (see [How samples are stored](#how-samples-are-stored)).

```sh
#!/bin/sh
TELLTAIL=http://localhost:5341/ingest/pprof?service=checkout\&label.host=$(hostname)
while true; do
  curl -s "http://localhost:6060/debug/pprof/profile?seconds=15" |
    curl -s -X POST "$TELLTAIL" -H "Authorization: Bearer $TELLTAIL_KEY" --data-binary @- > /dev/null
  curl -s "http://localhost:6060/debug/pprof/allocs?seconds=15" |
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

- **Frames** are function names, root first. A location without a function name is its binary's file name and address (`app.so 0x4f2a10`, the file name taken after the last `/` or `\`); inlined functions are frames of their own. Stacks keep their 1024 frames nearest the root, and names their first 512 characters (511 rather than split a character); a stack also stops before the frame that would take it past 128 KiB (its names' UTF-8 bytes plus 32 a frame), so a stack of very long names keeps fewer frames.
- **Labels** (string and numeric, numbers as text) are kept with each sample, and redacted like resource attributes (a service taken from a `service.name` label is redacted with it). An API key's applied properties are set as labels too; samples whose labels then match (or match once redacted) are added up into one row. `trace_id` and `span_id` labels holding hex ids are the sample's link to a span instead. A sample keeps at most 64 labels (the first by name), label names of up to 256 characters (a longer one is dropped) and values of up to 1024 characters. A pprof label with neither a string nor a number is the empty string.
- **Values** are whole numbers from 0 to 2^53 (9,007,199,254,740,992, the largest a browser reads exactly). A sample with a negative value or one past 2^53 is dropped and counted (`dropped` for pprof, the OTLP response's `partial_success` message); a stack whose samples add up past 2^53 refuses the profile. Sums that reads add up past 2^53 show as 2^53.
- **Service and environment**: the `service`/`environment` parameters for pprof, the resource's `service.name` and `deployment.environment.name` for OTLP. A sample with neither is listed with no service.
- **Time**: when the profile started and how long it ran. A flame graph reads every profile that overlaps its range (that started up to 5 minutes before it); the series counts a profile at its start.
- **Sample types and units** are at most 256 characters each; a longer one refuses the profile (`400` for pprof, a rejected OTLP profile).
- **Profile id**: an OTLP profile's `profile_id` when it is 16 bytes (and not all zero), else one made up at ingest, as for every pprof profile.
- Samples with a value of 0 aren't stored.

For in-use memory types (`inuse_space`, `inuse_objects`) each profile is a snapshot, so a range covering several snapshots adds them up: narrow the range to one profile to see what was in use then. The same goes for cumulative allocation types: Go's `/debug/pprof/heap` reports `alloc_space` and `alloc_objects` since the process started, so several of its profiles add up the same allocations again. Send `/debug/pprof/allocs?seconds=N` (a delta over those seconds) for allocations over time.

On [embedded storage](/operations/retention#when-data-is-deleted), a stack is stored as a list of frame ids, each the first 8 bytes of the SHA-256 of the frame's name, and each segment file of profile samples has a frames file beside it (`seg-<id>.frames`, also Parquet) holding the names of the ids it uses, once each. A flame graph or stack read picks its stacks by their ids first and then looks up only the names of the stacks it keeps, so deep stacks of long names don't take memory for the names of stacks it leaves out. A segment holding at most 16,384 distinct frames writes its ids as a dictionary (a few bits each), and one whose ids would make large pages is written in smaller row groups, each holding about 16 MB of ids at most (the ids, the levels placing them in their stacks, and the dictionary): a reader decompresses a row group's ids whole, so a segment of 8,192 stacks of 1,024 frames reads under a 64 MB DuckDB memory limit. A row group holds 2,048 rows at least, so one of stacks over about 950 frames deep with more distinct frames than that (written plain) holds more, and DuckDB, sorting on several threads, writes a segment of more rows than the row group size asked for but fewer than 2,048 more as one row group: such a segment is asked for 2,048 rows fewer, which splits it; at the least size, 2,048, it is instead written as its first 2,048 rows and then the rest. Writing it that way keeps its numbered rows until the second part is written, so a seal or merge of such a segment (2,049 to 4,095 rows of deep stacks) takes about 1.4 times the memory of an ordinary write: with a tight DuckDB memory limit, one whose rows only just fit could fail, and a merge of the same inputs fail on every pass. A few deep stacks set the row group size for their whole segment, so one mixing them with many shallow stacks can be larger: [Storage usage](/operations/storage-usage#profile-segments-in-smaller-row-groups) counts such segments. Segments written before frame ids are read as they are (their names in the stacks) until compaction rewrites them with ids: it merges the small ones, and each pass also rewrites up to 4 of the others, newest first, until none is left (trying no more than 8, reading a stack size the catalog lacks counting as a try, so a failure every one meets costs a pass little; one that failed is tried after the others next time, those that failed longest ago first), except those whose stacks are over `Storage:Compaction:MaxProfileStackBytes` (none at 0 or less), as a rewrite sorts its rows as a merge does. Archived ones stay as they are (rewriting one means downloading it and uploading it again) until retention deletes them. A hot table from before is converted when the server starts. On ClickHouse stacks are stored as names: its dictionary encoding already stores each distinct name once per part.

A frames file is deleted only with its segment, after the segment file. If one goes missing anyway (deleted by hand) or can't be read, reads show that segment's frames as `<unknown frame …>` and log a warning, compaction leaves the segment as it is (also with a warning), and **Settings › Storage** lists their frames files ([Storage usage](/operations/storage-usage)). Restore the file from a backup of the data folder to make the segment whole again. [`migrate events`](/operations/migration#events-to-clickhouse) looks the names up in the other frames files and the hot table (an id is a hash of its name), and if some are named nowhere it stops at the segment with an error naming the file; without a backup, `--unknown-frames placeholder` (or **Resume with placeholders** in the UI) copies those frames as `<unknown frame …>`.

Two names with the same id would show as one: reads and segments use one name per id, so stacks holding the other would show it instead. With 64-bit ids that takes billions of distinct names to happen by chance. On purpose, finding a name with the same id as a given one (someone else's frame) takes about 2^64 hashes; two new names sharing an id take about 2^32, but both are the sender's own frames.

### Limits

A small request can describe a great deal: a stack can refer to the same locations over and over, and every distinct stack and label set is a row of its own. So that a request can't expand far past what it sent, the characters it may store across all its rows grow with its size: 1 Mi, plus 64 for each byte it sent (uncompressed: the pprof profile, or the OTLP request as protobuf, plus any original pprof payload unzipped), and at most 64 Mi. Real profiles store 30 to 40 characters per byte. Every row counts its frames and labels, and also its own copy of the profile's resource attributes, sample type, unit, profile id, service and environment (each frame, label and resource attribute counting 16 more for its overhead), so a large resource sent with many distinct stacks reaches it quickly: a pprof profile past it is refused with `413`, an OTLP profile past it is rejected (`rejected_profiles`) while the request's other profiles are kept. OTLP profiles carrying their original pprof payload share one budget for unzipping those payloads: the request body limit (30 MB by default) for the whole request. A request that builds more rows than the ingest queue holds (`Ingest:QueueCapacity`, 50,000 by default) is refused as soon as it does (`413`, or `RESOURCE_EXHAUSTED` over gRPC), and can't be stored in part. A profile past these is far larger than profilers send; send fewer, shorter profiles if you reach them.

## Profiles page

**Profiles** shows the profiles in the time range (the last hour unless you pick another):

- **Service** picks one service's profiles, or all services'. **Profile type** lists the sample types sent; the page opens on a CPU type when there is one.
- The **series** above the graph shows the values over time, by when each profile started. Drag across it to narrow the range to those profiles.
- The **flame graph** draws the merged call stacks with the root (`total`) at the top and callees below: a frame's width is its total value (itself and what it called), and the gap at a frame's right edge is its self value. Click a frame to zoom into it; **Reset zoom** goes back to the root. Hover over a frame for its total and self values and their share of the whole.
- **Highlight functions** dims every frame whose name doesn't contain the text, and says how much of the total the highlighted frames hold.
- **Top functions** lists the functions with the most self value (time spent in the function itself), with their total value (counted once per stack, so recursion isn't counted twice). Click one to highlight that function exactly (`main.parse`, not `main.parseX`); typing in **Highlight functions** matches any name containing the text.
- With the keyboard, Tab reaches the flame graph; the arrow keys move between frames (left and right to the neighbouring frame, up to the caller, down to the first callee) and Enter or Space zooms into the frame.

To keep the page fast, a flame graph has at most 2048 frames: smaller call paths are left out, and the page says so. A left-out call still counts in its caller's total but not in its self, so it shows as unlabelled space under its caller, next to the caller's self; hovering the caller shows how much was left out. Merging reads at most 50,000 distinct stacks (or `Query:MaxRows` when lower), the largest first, and stops before the stack that would take it past 64 MiB (each stack counting its names' UTF-8 bytes plus 32 a frame, so at most about 2 million frames); the rest count in the root's self. Stacks past that are left out before their frames are read. The stacks read are merged into a call tree of at most 262,144 (256 Ki) frames before the 2048 are picked: a stack that would add one more stops at its last frame in the tree, its value counted in that frame's total but not its self, like a left-out call, and the page says the graph is cut. **Top functions** likewise counts at most 262,144 distinct function names, the first read (so those of the largest stacks): a name read after that isn't counted, and the graph is cut.

To pick the largest stacks, a flame graph sums the samples of every distinct stack in the range. On ClickHouse, those sums spill to disk past 512 MiB rather than hold one row per stack in memory, so a range of millions of distinct stacks fits a server with less memory to give it, at a cost in time. Measured over a million distinct stacks with a 32 MiB limit, across two runs each:

| ClickHouse | With the limit | Without it | Earlier versions' query, with the limit |
| --- | --- | --- | --- |
| 25.8 | 841–1,226 ms, 79.6–82.5 MiB | 683–892 ms, 117.3 MiB | 576–645 ms, 103.6–104.9 MiB |
| 26.11 | 918–942 ms, 59.7–64.1 MiB | 525–555 ms, 65.3–77.7 MiB | 696 ms, 69.3 MiB (one run) |

The query of earlier versions held a row per stack in memory whatever the limit. So the flame graph takes up to about twice the time, for memory that stays bounded. ClickHouse 26.11 needs less memory for the same flame graph, so there the limit saves little at this size; it is expected to matter past a few million stacks, which hasn't been measured.

The total, the stack count and the largest stacks come from one read of the samples, so they always agree, even with samples arriving as it runs. The largest stacks' frames are read after it: where the server takes one snapshot of the table for the whole query (`enable_shared_storage_snapshot_in_query`), that read sees the same samples. A server that rejects the setting gets the query again without it; there, a sample arriving between the two reads can leave one of the largest stacks without its frames, shown as part of the root and the graph marked as truncated, until the next refresh.

The service, type and range are kept in the page's URL, so a link opens the same view. Anyone who can sign in can see profiles; a [read API key](/ingest/#api-keys) can call the profile API. A user or key whose [access policies](/operations/access-policies) filter rows sees only the profiles their filter allows when it reads only `@Service`, `@Environment`, `@Resource.<key>` and `@Timestamp`; a filter on anything else keeps profiles from them.

## From a trace

In the [trace view](/features/traces), a span of at least 10 ms with a service has a **View profile** link in its details. It opens the Profiles page over the span's time:

- with the samples linked to the span (by an OTLP sample's link, or `trace_id`/`span_id` labels; a sample labelled with the span's `span_id` alone counts too), when there are any. The chart over time is hidden then: it places each profile at its start, usually before the span, so it would mostly be empty;
- otherwise with the span's service's profiles that overlap the span. A CPU profile usually covers 10 seconds or more, so this shows what the service did around the span, not only for it.

**Clear** drops the span and shows the service's profiles over the same time.

## API

All profile reads take `from` and `to` (within `Query:MaxRange` when set), stop when the request is cancelled, and need a signed-in user or a read API key.

- `GET /api/profiles/types` lists services and types: `{ types: [{ service, type, unit, profiles, total, lastSeen }], truncated }`. `profiles` counts distinct profile ids. On ClickHouse it is exact up to 4,000 and an estimate past that (within about 1%), so the count takes a fixed amount of memory per type however many profiles the range holds; it only picks the type the page opens on.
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

  `maxNodes` (16 to 20000, default 2048) caps the nodes; `traceId` keeps only samples linked to the trace and `spanId` those linked to the span (by the span id alone when both are given). A node left out of a truncated graph stays in its parent's `total` but not its `self`: what was left out under a node is its `total` less its `self` and its children's totals. `functions` counts the first 262,144 distinct names read (a graph with more is `truncated`). Values and totals are at most 2^53.
- `GET /api/profiles/series` takes the same filter plus `step` (seconds) and returns `{ step, points: [{ time, value }] }`.

See the [HTTP API](/reference/api#events-and-queries) for every parameter.

## Retention

Profile samples have their own age limit under **Settings › Retention** (`profilesDays`; kept forever by default); see [Retention](/operations/retention). **Settings › Storage** counts them apart from events, spans and metrics.
