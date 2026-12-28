# Performance baseline

Recorded 2026-12-03 on `7049f0d` (main) with the embedded store (DuckDB + Parquet), default settings.
ClickHouse not measured yet.

**Machine:** Apple M3 Pro (12 cores), 36 GB RAM, macOS 26.6.2, .NET 10.0.0 (SDK 10.0.100, Arm64 RyuJIT).
Server and load generator ran on the same machine. **Not a quiet machine:** another workload (an integration test
run at up to ~4.6 cores, plus a container VM at ~1 core) was running at the same time (load average 8–24), so treat
these as a floor and compare runs only on the same machine and conditions.

## Hot paths (BenchmarkDotNet, `--job short`)

Per event where noted (each invocation handles a 100-event payload); otherwise per call.

| Benchmark | Mean | Allocated |
|---|--:|--:|
| CLEF read (parse + normalize), per event | 2.69 µs | 7.1 KB |
| CLEF normalize (pre-parsed JSON), per event | 1.92 µs | 6.1 KB |
| OTLP logs protobuf (parse + map), per event | 2.39 µs | 9.7 KB |
| OTLP logs JSON (parse + map), per event | 11.97 µs | 28.4 KB |
| OTLP spans protobuf (parse + map), per span | 1.13 µs | 3.9 KB |
| Message template render | 0.29 µs | 816 B |
| TQL parse filter | 0.96 µs | 3.3 KB |
| TQL translate filter (DuckDB) | 1.24 µs | 9.4 KB |
| TQL translate filter (ClickHouse) | 2.63 µs | 31.9 KB |
| TQL parse + translate aggregate (DuckDB) | 2.66 µs | 13.3 KB |
| `EventPredicate` compile | 0.20 µs | 1.6 KB |
| `EventPredicate` eval, per event | 0.07 µs | 125 B |
| Redact, no match (default rules), per event | 0.29 µs | 0 B |
| Redact, match (mask + re-render + scrub), per event | 1.27 µs | 2.3 KB |

## End to end (load generator, Release server)

### Ingest

| Mode | Concurrency × batch | Throughput | p50 / p90 / p99 ms | Errors |
|---|---|--:|---|---|
| CLEF, sustained 7 min (45.9M events, 44 seals) | 32 × 1000 | **105,700 events/s** | 227 / 685 / 1008 | 0 |
| CLEF | 32 × 1000 | 115,000 events/s | 209 / 653 / 917 | 0 |
| OTLP logs, protobuf | 32 × 1000 | 68,400 events/s | 357 / 951 / 1108 | 64 × 429 |
| OTLP logs, JSON | 32 × 1000 | 55,600 events/s | 426 / 1040 / 1208 | 51 × 429 |
| OTLP traces, protobuf | 32 × 1000 | 88,400 spans/s | 277 / 767 / 977 | 0 |
| CLEF, small batches | 8 × 100 | 11,700 events/s | 62 / 65 / 252 | 0 |
| CLEF, paced 100 req/s | 8 × 100 | 10,000 events/s | 46 / 63 / 160 | 0 |

30 s runs unless noted. Small-batch latency sits on `Ingest:BatchDelay` (50 ms): a request is acknowledged only
after its batch commits. 429s are the ingest queue being full (`Ingest:QueueCapacity`), i.e. backpressure working.

### Query (over the 45.9M events above, hot table + 44 segments)

| Query | Concurrency | Throughput | p50 / p90 / p99 ms |
|---|---|--:|---|
| search `StatusCode >= 500` (3% match, page of 100) | 1 | 26 req/s | 37 / 39 / 56 |
| search `StatusCode >= 500` | 8 | 89 req/s | 74 / 145 / 258 |
| search `RequestId = 'no-such-id'` (no match: full scan) | 1 | 0.1 req/s | 6066 / 6836 / 6836 |
| search `'no such text'` (message, no match: full scan) | 1 | 0.7 req/s | 1269 / 1649 / 1909 |
| `select count(*) group by time(1m), @Level` | 1 | 2.0 req/s | 479 / 633 / 836 |
| `select count(*), percentile(Elapsed, 95) where StatusCode >= 400 group by Application` | 1 | 0.1 req/s | 6299 / 6882 / 6882 |

20 s runs; requests still in flight when a run ends are not counted, hence the tiny counts for slow queries.

### Property shredding (before / after)

Recorded 2026-12-03, `main` (`origin/main`) vs this change, same machine, back to back (load average 15–28 from other
work). Each server ingested CLEF for 110 s (32 × 1000) into a fresh data folder with `Storage__Seal__Interval=00:00:10`
and `Storage__Compaction__Enabled=false`, so everything was sealed (13 segments, no hot rows): 12.70M events before, 12.31M
after. Queries: concurrency 1, 20 s each, p50 ms; second of two rounds (the first, in the other order, agreed).

| Query | Before | After |
|---|--:|--:|
| search `RequestId = 'no-such-id'` (no match: full scan) | 953 | **83** |
| search `StatusCode = 999` (no match) | 977 | **24** |
| search `Path like '/nothing/%'` (no match) | 990 | **23** |
| search `StatusCode >= 500` (page of 100) | 78 | **17** |
| search `'no such text'` (message, not shredded: control) | 239 | 216 |
| `select count(*), percentile(Elapsed, 95) where StatusCode >= 400 group by Application` | 1310 | **287** |
| `select count(*) where StatusCode >= 500` | 1291 | **16** |

Cost: segments 91 → 117 bytes per event (+28%: the JSON column is kept whole next to the typed columns); ingest
115,100 → 111,600 events/s (within run-to-run noise).

### Token bloom sidecars (before / after)

Recorded 2026-12-03, `main` (`4c3a6f3`) vs this change, same machine, back to back (load average 7–15 from other
work). Each server ingested CLEF for 2 × 55 s (32 × 1000) into a fresh data folder with `Storage__Seal__Interval=00:00:10`
and `Storage__Compaction__Enabled=false`; between the two runs, 3 events "Payment declined for order …" were posted, so
that term is in one segment only. Everything sealed (14 segments, no hot rows): 14.50M events before, 13.87M after.
Queries: concurrency 1, 20 s each, p50 ms; second of two rounds (the first agreed within a few ms).

| Query | Before | After |
|---|--:|--:|
| search `'no such text'` (in no segment) | 236 | **1.1** |
| search `'declined for order'` (selective: 3 events, one segment) | 240 | **45** |
| search `'responded 500'` (common: page of 100 from the newest segment) | 39 | 44 |
| `select count(*) where 'declined for order'` | 204 | **25** |
| `select count(*) where 'responded 500'` (common: every segment scanned) | 209 | 244 |

The common-term rows can't skip anything; their difference is within this machine's run-to-run noise (other work).
Cost: sidecars 81 KB next to 1.61 GB of segments (the generator's messages have a small vocabulary; messages with a
random 32-hex id each: 90 KB per 1M-event, 41 MB segment, 0.2%); a seal of 1M generator events 0.12 → 0.5 s (building
the sidecar re-reads the messages; since cut to ~0.3 s, see "Sidecar build cost on seal" below); ingest 131,200 → 125,500 events/s (within noise).

### Sidecar build cost on seal (profiled)

Recorded 2026-12-04, `main` (`7589a33`) vs #123, same machine, back to back (load average 8–11 from other work), so
best of three. A scratch harness appended 1M generator-like events ("HTTP GET /api/orders responded 200 in 12.3456 ms")
to a fresh store and timed one `SealAsync`, sidecars off and on; "random ids" appends a 32-hex id to each message.

Profile of the sidecar step on `main` (1M messages, 14,707 distinct grams): reading `lower(message)` back from the new
Parquet file ~60–115 ms; adding every 4-gram hash to a `HashSet<ulong>` (~50M adds, almost all repeats) ~270–400 ms;
building and writing the filter < 10 ms. `SELECT DISTINCT lower(message)` didn't help (messages are nearly all
distinct). Fix: a direct-mapped cache of recently seen gram hashes (`RecentGrams`, 2^18 slots) in front of the set
skips repeats with one array check. Gram loop alone (in-memory, best of 5): 460 → 81 ms; with random ids 931 → 294 ms.

| Seal of 1M events | Sidecars off | Sidecars on, `main` | Sidecars on, #123 |
|---|--:|--:|--:|
| Generator messages | 0.16–0.18 s | 0.54 s (+0.36) | **0.30 s (+0.14)** |
| With random ids | 0.19 s | 1.00 s (+0.81) | **0.51 s (+0.22)** |

What is left is mostly reading the messages back and hashing each gram once.

### Four cores (#126)

Recorded 2026-12-05 on `4bc6e80` (main), Release, embedded store. **Machine:** AMD Ryzen 7 9800X3D (8 cores, 16
threads), 32 GB RAM, Windows 11, .NET 10.0.15. Not a dedicated 4-core machine: the server was limited to 4 physical
cores of this desktop CPU, one thread each (`start /affinity 55`; `Environment.ProcessorCount` sees 4, DuckDB sizes its
worker threads from the whole machine and they share those 4 CPUs), with the CPU's full cache, clocks and memory
bandwidth, which a typical 4-vCPU cloud VM (2 cores, 2 threads each) doesn't have. The load generator ran on the other
4 cores (`/affinity FF00`). Not a quiet machine: a code review's build and test run was active during the ingest and
the 4-core searches. Fresh data folder, `Storage__Seal__Interval=00:00:10`, `Storage__Compaction__Enabled=false`,
gRPC off.

| Ingest | Concurrency × batch | Throughput | p50 / p90 / p99 ms | Errors |
|---|---|--:|---|---|
| CLEF, sustained 120 s (8.88M events) | 32 × 1000 | **74,000 events/s** | 341 / 934 / 1792 | 0 |

Then, over those 8.88M events (all sealed: 12 segments, 1.04 GB, ~117 bytes per event), searches with no match,
concurrency 1, 20 s each, p50 ms. "16 threads": the same data afterwards, the server restarted without affinity and
the load generator still on `FF00` (sharing CPUs with the server), with no other work running. Part of the
4-core/16-thread gap is the review's build and test run during the 4-core searches.

| Search (no match) | 4 cores | 16 threads |
|---|--:|--:|
| `StatusCode = 999` (shredded number) | 69 | — |
| `Application = 'no-such-app'` (shredded string) | 75 | — |
| `RequestId = 'no-such-id'` (shredded string, a distinct value per event) | 181 | 89 |
| `Client.Ip = 'no-such-ip'` (nested: not shredded, read from the JSON) | **1,311** | 656 |
| `'no such text'` (message: token bloom sidecars) | 5.5 | — |

A filter read from the JSON scans ~6.8M of these generator events per second on 4 cores (1.5 s per 10M), ~13.5M on
16 threads.

### Nested property paths shredded (#213, before / after)

Recorded 2026-12-08, `main` (`8f5b2f6`) vs this change, same machine and setup as "Four cores (#126)" above (Ryzen 7
9800X3D, server on 4 physical cores with `ProcessorAffinity` 0x55, load generator on 0xFF00, Release, fresh data folder,
`Storage__Seal__Interval=00:00:10`, `Storage__Compaction__Enabled=false`, gRPC off), back to back with no other build or
test running (desktop apps open). Each server ingested CLEF for 175 s (32 × 1000), then searches with no match ran at
concurrency 1, 20 s each, p50 ms, second of two rounds (the first agreed within 1%).
Ingest was 53,200 events/s before and 66,000 after (run-to-run noise on this desktop: an earlier 120 s run of `main` gave
51,500), so the stores differ in size; per 10M events normalizes for it.

| Search (no match), 4 cores | Before: 9.35M events, 19 segments | After: 11.58M events, 18 segments | Per 10M, before → after |
|---|--:|--:|--:|
| `Client.Ip = 'no-such-ip'` (nested; after: shredded) | 1,816 | **149** | 1.94 s → **0.13 s** |
| `Client.Agent = 'no-such-agent'` (nested; after: shredded) | 1,798 | **81** | 1.92 s → **0.07 s** |
| `RequestId = 'no-such-id'` (shredded both, a distinct value per event) | 178 | 210 | 0.19 s → 0.18 s |
| `StatusCode = 999` (shredded both) | 74 | 80 | 0.08 s → 0.07 s |

Each segment now shreds the generator's 9 scalar paths (7 top-level, `Client.Ip`, `Client.Agent`) instead of 7. Cost:
segments 116.7 → 120.3 bytes per event (+3%). This machine scanned the JSON more slowly than in #126 (`main`:
1,816 ms over 9.35M here, 1,311 ms over 8.88M then), so the before column is slower than #126's 1.5 s per 10M.

### Histogram percentiles, DuckDB (`MetricBenchmarks`)

Recorded 2026-12-07 on the metrics branch (#165), before (`9d56a69`) and after numbering bucket layouts in
`DuckDbDialect.SumArrays`, back to back, BenchmarkDotNet `--job short`, Release. **Machine:** AMD Ryzen 7 9800X3D (8
cores, 16 threads), 32 GB RAM, Windows 11, .NET 10. Hot table only: 20 cumulative series exported every 10 s, all with
the same bounds; "points × buckets" is the data points read and the bucket counts per point.

| Query | Points × buckets | Before | After |
|---|---|--:|--:|
| `metric percentile(latency, 99)` | 20k × 160 | 882 ms | **223 ms** |
| `metric percentile(latency, 99) group by time(1m), host` | 20k × 160 | 1,398 ms | **292 ms** |
| `metric percentile(latency, 99)` | 100k × 160 | 4,070 ms | **1,270 ms** |
| `metric percentile(latency, 99) group by time(1m), host` | 100k × 160 | 9,075 ms | **1,671 ms** |
| `metric percentile(latency, 99)` | 20k × 1024 | not run (a review measured 187 s) | **1,647 ms** |
| `metric percentile(latency, 99) group by time(1m), host` | 20k × 1024 | not run | **2,795 ms** |
| `metric count(latency)` (control: no bucket arrays) | 100k × 160 | 168 ms | 160 ms |

Before, every unnested bucket carried its point's whole bounds list as a group key (hashed and compared per bucket);
after, each group's layouts are numbered (`dense_rank`) and only the number is unnested, the bounds joined back per
group. What is left is unnesting and summing each bucket (100k × 160 = 16M), about 1 s over the plain read.

### TQL translation at the term cap (#322, before / after)

Recorded 2026-12-09, `main` (`5ffe547`) vs this change, back to back, BenchmarkDotNet `--job short --inProcess`,
Release. **Machine:** AMD Ryzen 7 9800X3D (8 cores, 16 threads), 32 GB RAM, Windows 11, .NET 10. Not a quiet machine
(other builds ran at times). `TranslateCapBenchmarks`: each shape ORed up to the length limit, then ORed with more of
itself while within the 10,000-term cap (`SignalFilter.MaxCombinedSize`); one translation per operation.

| Shape | Terms | SQL (ClickHouse / DuckDB) | ClickHouse before | ClickHouse after | DuckDB before | DuckDB after |
|---|--:|--:|--:|--:|--:|--:|
| `a % a % … = b` (60 deep) | 9,919 | 4.4M / 1.0M chars | 260 ms, 318 MB | **8.8 ms, 27 MB** | 8.3 ms, 72 MB | **2.2 ms, 6.5 MB** |
| nested `if` (20 deep) `= c` | 9,424 | 3.0M / 0.5M | 78 ms, 272 MB | **8.7 ms, 20 MB** | 2.6 ms, 45 MB | **1.6 ms, 5.1 MB** |
| `a = b` | 9,215 | 4.6M / 1.9M | 21 ms, 74 MB | **12 ms, 41 MB** | 5.3 ms, 30 MB | 6.9 ms, **17 MB** |
| `a{i} = {i}` | 9,855 | 2.1M / 0.4M | 8.5 ms, 30 MB | 9.3 ms, **22 MB** | 0.98 ms, 5.7 MB | 1.09 ms, **5.0 MB** |
| `a[*][?].b[*][?] = 1` | 8,049 | 1.6M / 0.3M | 2.9 ms, 37 MB | **2.4 ms, 9.4 MB** | 0.73 ms, 6.4 MB | **0.59 ms, 1.9 MB** |
| `QueryBenchmarks` filter (everyday) | 23 | 3,271 / 629 | 3.6 µs, 50 KB | **2.9 µs, 32 KB** | 1.30 µs, 10.3 KB | 1.33 µs, **8.9 KB** |

Before, each level of the SQL copied the text of the levels inside it, so a translation allocated its SQL's size
times its depth (38 times the SQL for the `%` chain); after, SQL is built from `SqlFragment`s that hold their parts and
is copied once, about 3 to 6 times the SQL in all for SQL of this size. Small SQL costs more per byte, since a
translation has costs of its own: the everyday filter allocates about 7 times its SQL on DuckDB (8.4 before), 5 on
ClickHouse (7.9 before).

Flat runs of comparisons copied little before, so the gain there is allocation, not time, and the times are within
this machine's run-to-run variance, which goes both ways. ClickHouse `a{i} = {i}` was 9% slower above (7.6 → 8.3 ms in the
reviewers' run), but at parity or faster in a stopwatch harness run alternately with `main` three times (best of 5;
5.6 ms before, 5.4–5.5 ms after). DuckDB `a = b` was slower above; in that harness it has
been slower (5.9–6.7 ms before, 6.0–7.1 after) and faster (5.8–7.2 before, 5.0–5.6 after), and the reviewers
measured it faster. The everyday DuckDB filter is 1.3 µs before, 1.3–1.4 µs after.

### Rollup segment files, embedded store (#356, `RollupBenchmarks`)

Recorded 2026-12-25, BenchmarkDotNet `--job short`, Release. **Machine:** AMD Ryzen 7 9800X3D (8 cores, 16 threads),
32 GB RAM, Windows 11, .NET 10; not a quiet machine (other builds ran at times). One rollup,
`select count(*), sum(Bytes) group by @Service` (five states), its rows generated straight into the store: 1,000
groups at 1 minute for 30 days (43.2M rows) and 100 groups at 1 hour for 3 years (2.6M rows). "Sealed": every day
in files; "the last day, hot": all but the last day sealed.

| Operation | 1,000 groups, 1m, 30 d | 100 groups, 1h, 3 y |
|---|--:|--:|
| Read 30 days, all hot | 127 ms | 7.7 ms |
| Read 30 days, sealed | **45 ms** | **5.6 ms** |
| Read the last day, hot (the rest sealed) | 15 ms | 5.4 ms |
| Advance a day (build a day from the events) | 125 ms | 23 ms |
| Late write into a sealed day (an hour: unseal the day, write) | 214 ms | 40 ms |
| Seal a day, then checkpoint | 266 ms | 57 ms |
| Hot footprint of the rows (checkpointed) | 132.5 MiB | 9.2 MiB |
| Freed by sealing everything and a checkpoint | **98.5%** | **91.9%** |

Acceptance: a sealed read at most 2× the all-hot read (0.35× and 0.72×) and at least 80% of the rows' hot footprint
freed: **met**. The files hold the lists' items as columns (`bucket, t0.., n0.., v0..`): with the lists themselves
(`texts`, `numbers`, `vals`) the 30-day sealed read of 43.2M rows took 809 ms (5.8× hot), nearly all of it decoding
the Parquet lists.

### Hidden attributes on metric reads (#431, `MetricAccessBenchmarks`)

Recorded 2026-12-28, BenchmarkDotNet `--job short`, Release. **Machine:** AMD Ryzen 7 9800X3D (8 cores, 16 threads),
32 GB RAM, Windows 11, .NET 10; ClickHouse 25.8 in Docker Desktop on the same machine. **Not a quiet machine:** up to
three other builds ran at the time. `metric count(cpu)` over 500k gauge points (500 series every 10 s, ~2.8 h) for a
caller whose policy hides 1, 4 or 10 attributes, the series carrying one left out: "per key" is the form before (two
tests per key, `not has(key) and typeof(key) = null`, each reading the attributes JSON), "key set" one test of each
point's keys (`AttributesAbsent`). Points have 6 or 40 attributes. DuckDB sealed is the points in Parquet segments,
hot the table. Both forms run in the same session; each cell is two runs back to back (run 4 / run 5).

| Attributes | Hidden keys | Store | Per key | Key set |
|--:|--:|---|--:|--:|
| 6 | 1 | DuckDB sealed | 105 / 118 ms | **6.0 / 8.6 ms** |
| 6 | 1 | DuckDB hot | 86 / 101 ms | **4.6 / 5.4 ms** |
| 6 | 1 | ClickHouse | 63 / 107 ms | **30 / 65 ms** |
| 6 | 4 | DuckDB sealed | 426 / 456 ms | **7.8 / 8.0 ms** |
| 6 | 4 | DuckDB hot | 379 / 429 ms | **6.1 / 5.9 ms** |
| 6 | 4 | ClickHouse | 333 / 577 ms | **41 / 52 ms** |
| 6 | 10 | DuckDB sealed | 1,068 / 1,187 ms | **6.6 / 7.2 ms** |
| 6 | 10 | DuckDB hot | 1,013 / 1,179 ms | **5.1 / 5.4 ms** |
| 6 | 10 | ClickHouse | 864 / 793 ms | **83 / 71 ms** |
| 40 | 1 | DuckDB sealed | 847 / 828 ms | **8.1 / 6.9 ms** |
| 40 | 1 | DuckDB hot | 794 / 782 ms | **222 / 221 ms** |
| 40 | 1 | ClickHouse | 456 / 233 ms | **132 / 133 ms** |
| 40 | 4 | DuckDB sealed | 3,402 / 3,351 ms | **7.7 / 7.2 ms** |
| 40 | 4 | DuckDB hot | 3,178 / 3,056 ms | **251 / 222 ms** |
| 40 | 4 | ClickHouse | 953 / 982 ms | **560 / 223 ms** |
| 40 | 10 | DuckDB sealed | 8,569 / 8,205 ms | **7.9 / 7.1 ms** |
| 40 | 10 | DuckDB hot | 7,430 / 8,289 ms | **291 / 234 ms** |
| 40 | 10 | ClickHouse | 3,190 / 2,454 ms | **762 / 315 ms** |

The key set is faster on every store, width and number of keys, so both stores use it. Per key grows with the
keys (two JSON reads each); the key set reads the keys once, so it grows with the attributes per point instead (hot
DuckDB, 6 → 40 attributes: 5 → 220 ms; ClickHouse 30–80 → 130–760 ms, the widest spread run to run). Sealed DuckDB
stays at ~7 ms whatever the width or keys, which per key doesn't (an observation, not a measured cause: the 500
series' attribute texts repeat, likely dictionary-encoded in the Parquet files). Runs 1–3
(6 attributes, sealed DuckDB and ClickHouse, with `avg(cpu) group by time(5m), route` as well) gave the same
ratios: 10 keys, DuckDB 1,081–1,311 → 6.3–7.1 ms (count), 1,211–1,314 → 51–52 ms (avg); ClickHouse 762–1,659 → 60–70 ms
(count), 870–1,216 → 144–217 ms (avg).

### Against the plan's targets

- Ingest ≥ 30k events/s on 4 cores: **met**, 74,000 events/s on 4 cores of a desktop CPU (affinity-limited, not a
  dedicated machine; 2.5× the target); 105,700 unconstrained on the 12-core M3 Pro above.
- Property filter over 10M events < 1 s: **met for shredded properties** (each segment's 16 most frequent property paths,
  nested ones up to four keys deep too, by default; more with `Storage:ShreddedProperties`). The no-match filter the target was measured with,
  `RequestId = 'no-such-id'`, took 6,066 ms over 45.9M events before shredding (1.3 s per 10M, on the M3 Pro above
  under other load) and 181 ms over 8.88M here (0.2 s per 10M, 4 cores); on one machine, shredding took it from 953 to
  83 ms over ~12.3M (property shredding, above). **Revised** for properties read from the JSON (outside a segment's
  shredded set): < 2 s per 10M on 4 cores (measured ~1.5 s; ~0.75 s on 16 threads). Nested paths are shredded since
  #213: `Client.Ip = 'no-such-ip'` 149 ms over 11.58M on 4 cores (0.13 s per 10M; 1.94 s before on that machine).

## Reproduce

```sh
# Hot paths (all, or e.g. --filter '*Redaction*'); also the manual "Benchmarks" workflow (bench.yml)
dotnet run -c Release --project bench/TellTail.Benchmarks -- --filter '*' --job short
# Histogram percentiles on the embedded store only
dotnet run -c Release --project bench/TellTail.Benchmarks -- --filter '*Metric*' --job short
# Rollup segment files (prints each shape's freed hot footprint)
dotnet run -c Release --project bench/TellTail.Benchmarks -- --filter '*RollupBenchmarks*' --job short
# Hidden attributes on metric reads (DuckDB sealed and hot; ClickHouse too with a server: a connection string without a database)
TELLTAIL_BENCH_CLICKHOUSE='Host=localhost;Port=8123;Username=default;Password=' dotnet run -c Release --project bench/TellTail.Benchmarks -- --filter '*MetricAccess*' --job short

# Server (Release, fresh data dir, gRPC listener off)
dotnet build src/TellTail.Server -c Release
Storage__DataPath=/tmp/telltail-bench Ingest__OtlpGrpcUrl= \
  dotnet src/TellTail.Server/bin/Release/net10.0/TellTail.Server.dll --urls http://127.0.0.1:5341

# First admin + an API key with ingest and read permission
curl -f -c jar -H 'X-TellTail-Csrf: 1' -H 'Content-Type: application/json' \
  -d '{"userName":"bench","password":"Bench-pass-123!"}' http://127.0.0.1:5341/api/auth/setup
export TELLTAIL_API_KEY=$(curl -s -b jar -H 'X-TellTail-Csrf: 1' -H 'Content-Type: application/json' \
  -d '{"title":"bench","permissions":["ingest","read"]}' http://127.0.0.1:5341/api/apikeys | jq -r .token)

# Load (options: --help)
dotnet run -c Release --project bench/TellTail.LoadGen -- --mode clef --concurrency 32 --batch 1000 --duration 30
dotnet run -c Release --project bench/TellTail.LoadGen -- --mode otlp-logs --rate 100 --concurrency 8 --batch 100
dotnet run -c Release --project bench/TellTail.LoadGen -- --mode search --concurrency 1 --query "StatusCode >= 500"
dotnet run -c Release --project bench/TellTail.LoadGen -- --mode aggregate --query "select count(*) group by @Level"

# Server on 4 cores, load generator on 4 others (Linux: second threads are usually CPU n+8 on an 8-core CPU; check
# with lscpu -e=CPU,CORE). Windows, from PowerShell: cmd /c start "" /affinity 55 ... and /affinity FF00 ...
dotnet build src/TellTail.Server -c Release && dotnet build bench/TellTail.LoadGen -c Release
Storage__DataPath=/tmp/telltail-4core Ingest__OtlpGrpcUrl= Ingest__RequireApiKey=false \
  Storage__Seal__Interval=00:00:10 Storage__Compaction__Enabled=false \
  taskset -c 0-3 dotnet src/TellTail.Server/bin/Release/net10.0/TellTail.Server.dll --urls http://127.0.0.1:5341
taskset -c 4-7,12-15 dotnet bench/TellTail.LoadGen/bin/Release/net10.0/TellTail.LoadGen.dll --mode clef --concurrency 32 --batch 1000 --duration 120
# First admin + read key as above; wait ~20 s after the load ends (seal interval 10 s) so no rows are left in the hot table
taskset -c 4-7,12-15 dotnet bench/TellTail.LoadGen/bin/Release/net10.0/TellTail.LoadGen.dll --mode search --concurrency 1 --duration 20 --query "Client.Ip = 'no-such-ip'"
```
