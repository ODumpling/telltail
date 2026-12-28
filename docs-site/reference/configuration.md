# Configuration reference

TellTail reads standard ASP.NET Core configuration: `appsettings.json` next to the server binary, environment variables and command-line arguments (later sources win). Keys are written `Section:Key` here; as environment variables, replace `:` with a double underscore (`Storage:DataPath` → `Storage__DataPath`). Lists and maps use index or name segments (`Alerts:Webhook:AllowedNetworks:0`, `Auth:Oidc:Roles:Admin:0`).

Where to put settings:

| Install | Settings |
| --- | --- |
| Docker | `docker run -e Name=value` |
| Linux service | `/etc/telltail/telltail.env`, then `sudo systemctl restart telltail` |
| Windows service | `HKLM\SYSTEM\CurrentControlSet\Services\TellTail\Environment`, then `Restart-Service TellTail` |
| Helm | `env` in the chart values |

Durations use .NET `TimeSpan` format: `00:00:30` is 30 seconds, `01:00:00` one hour, `1.00:00:00` one day. A dash means the setting is unset by default. This page lists every TellTail setting; a test fails if a setting exists in the code but not here, or its default differs.

## Storage

| Key | Default | Meaning |
| --- | --- | --- |
| `Storage:Provider` | `Embedded` | Event and span store: `Embedded` (DuckDB + Parquet in the data folder) or `ClickHouse`. Unset after a completed [migration](/operations/migration) means ClickHouse |
| `Storage:DataPath` | `data` | Data folder; relative paths resolve against the content root (the app folder for services). The Docker image sets `/data`, the Linux service `/var/lib/telltail`, the Windows service `C:\ProgramData\TellTail` |
| `Storage:MaxBytes` | — | Most the event store holds, on disk and in object storage: events, spans, metrics and profiles. Past it, ingest is refused (`507`; gRPC `RESOURCE_EXHAUSTED`) until [retention](/operations/retention) makes room; syslog and GELF messages are dropped and counted, Kafka and object storage inputs wait. Measured every 30 seconds, so it can be passed by what comes in meanwhile. Unset: no limit |
| `Storage:MemoryBytes` | — | Most memory the embedded store's database takes, at least `671088640` (640 MiB), which sealing needs. Unset: 80% of the machine's (or container's), or 40% with [tenants](/operations/tenants#limits) on |
| `Storage:Threads` | — | Threads of the embedded store's database. Unset: one per core |
| `Storage:Seal:Interval` | `00:15:00` | Seal the hot table into a Parquet segment once its oldest unsealed row has waited this long (embedded store); also how often old rollup buckets are sealed into files ([Rollups](/features/rollups#in-the-embedded-store)) |
| `Storage:Seal:MaxRows` | `1000000` | ... or once the hot table holds this many rows |
| `Storage:Seal:MaxProfileStackBytes` | `1073741824` | ... and profile samples also once their stacks' sizes (names' UTF-8 bytes plus 32 a frame) add up to this many bytes (1 GiB): a seal sorts the whole hot table, so sealing 1 GiB of stacks can take a few GB of memory; lower it on hosts with little RAM. Values of 0 or less count as 1 (a seal at every check, about each second, while there are hot profile samples), as `MaxRows` does |
| `Storage:Retention:Interval` | `01:00:00` | Time between [retention](/operations/retention) passes (one also runs at startup) |
| `Storage:Compaction:Enabled` | `true` | Merge small segments of a finished UTC hour, then of a finished UTC day, in the background, and rewrite profile segments written before frame ids, a few a pass (embedded store; leader node only in scaled mode) |
| `Storage:Compaction:Interval` | `00:10:00` | Time between compaction passes (one also runs at startup) |
| `Storage:Compaction:MaxRows` | `10000000` | A merged segment holds at most this many rows; segments with half as many are left as they are |
| `Storage:Compaction:MaxProfileStackBytes` | `1073741824` | ... and a merged profile segment's stacks' sizes (names' UTF-8 bytes plus 32 a frame) add up to at most this many bytes (1 GiB); profile segments with half as much are left as they are. A merge sorts all its rows, as a seal does, so merging 1 GiB of stacks can take a few GB of memory: lower it, as `Storage:Seal:MaxProfileStackBytes`, on hosts with little RAM. Profile segments written before frame ids with more aren't rewritten with them either. At 0 or less, profile segments aren't merged or rewritten |
| `Storage:ShreddedProperties` | `16` | Each segment written also stores up to this many of its most frequent property paths as typed columns, so filters and numeric aggregates on them skip the JSON (embedded store). A path is a top-level property or a key of nested objects up to four keys deep (`Client.Ip`, apart from a top-level property called `Client.Ip`); a path inside an array is never one. Where paths are equally frequent, shallower ones win. `0` turns it off |
| `Storage:Bloom:Enabled` | `true` | Write a token filter next to each new segment so text searches on the message skip segments that can't contain the term (embedded store) |
| `Storage:Bloom:FalsePositiveRate` | `0.01` | Chance a segment without the term is still scanned; lower means bigger filter files |
| `Storage:Archive:Enabled` | `false` | Move sealed segments to an S3-compatible bucket ([tiered storage](/operations/tiered-storage); embedded store, leader node only). Off with a bucket set: nothing new is archived, archived segments stay readable |
| `Storage:Archive:After` | `7.00:00:00` | A segment is archived once its newest row is older than this (at least `01:00:00`) |
| `Storage:Archive:Interval` | `00:10:00` | Time between archive passes (one also runs at startup) |
| `Storage:Archive:Bucket` | — | The bucket. Required while `Enabled`, and while any segment is archived |
| `Storage:Archive:Prefix` | — | Object keys start with this (a `/` is added), then the segment's path in the data folder, e.g. `telltail/segments/events/2026/12/03/seg-....parquet` |
| `Storage:Archive:ServiceUrl` | — | The service's `http` or `https` URL for S3-compatible services other than AWS; unset is AWS |
| `Storage:Archive:Region` | — | The region; unset: `AWS_REGION` or the profile, or `us-east-1` with a `ServiceUrl` |
| `Storage:Archive:ForcePathStyle` | `false` | Address the bucket in the path (`https://host/bucket/key`), as most self-hosted services need |
| `Storage:Archive:AccessKeyId` | — | With `SecretAccessKey`; unset: the usual credential sources (environment, profile, instance or pod role) |
| `Storage:Archive:SecretAccessKey` | — | Never logged; prefer an environment variable or a secret store over `appsettings.json` |
| `Storage:Archive:CacheBytes` | `10737418240` | Archived segments downloaded for queries are kept in `<data>/archive-cache` up to this many bytes (10 GiB), least recently used dropped first; emptied at startup |
| `Storage:Archive:StallTimeout` | `00:05:00` | An upload to the bucket (an archived segment, a file of an [event data snapshot](/operations/snapshots) in object storage, or a part of either) that sends nothing for this long is given up and sent again, up to 3 times in all, each retry logged as a warning. A slow upload that keeps sending is never cut off. At least `00:00:10` |
| `Storage:Archive:MaxQueryBytes` | — | Most bytes of archived segments one query of a caller no [access policy](/operations/access-policies) applies to may read (restricted callers: `RestrictedReads`) (downloaded, or already cached); a query needing more is refused (`400`, `range_too_large`) before downloading what would take it past. Unset: `CacheBytes`, but at least 10 GiB (`10737418240`), so a small or zero cache doesn't refuse every query. Per-filter retention isn't limited by it |
| `Storage:Archive:RestrictedReads` | `false` | Whether callers an [access policy](/operations/access-policies#archived-data) applies to read archived segments. `MaxQueryBytes` can't limit them (a refusal, or the size it names, would tell them how much archived data their scope leaves out). `false`: their queries leave archived segments out, as if not stored (data older than about `After`). `true`: they read them with no limit in bytes, bounded only by `Query:Timeout` and `Query:MaxRange` ([Tiered storage](/operations/tiered-storage#callers-under-access-policies)) |
| `Storage:ClickHouse:ConnectionString` | — | ClickHouse connection (ClickHouse 24.3 or later, see [supported versions](#supported-clickhouse-versions)), e.g. `Host=ch;Port=8123;Database=telltail;Username=...;Password=...`. The database is created if missing |
| `Storage:ClickHouse:TraceSpillBytes` | `536870912` | Bytes past which a [trace search](/features/traces#memory-on-clickhouse)'s sort of the candidate spans and its aggregation by trace, and the waterfall's sort, spill to disk (512 MiB; `max_bytes_before_external_sort` and `max_bytes_before_external_group_by`, a sort's limit shared among the query's threads). It also caps the trace ids a search holds to read their spans (`max_bytes_in_set`: a set in memory at its size, one spilled while it is built at 16 bytes an id): from ClickHouse 26.10 the set spills to disk once the query holds this less 16 MiB (`max_bytes_before_external_set`, half of this at 32 MiB and under; a set held alone spills once its hash table's next growth would pass the threshold, from about 2.2 million ids at the default, a smaller one once built if the search's sort and aggregation take the query past the threshold), or sooner where the server's ratio is lower (`max_bytes_ratio_before_external_set`), with a quarter of this each for the spilled set's Bloom filter and block cache; past the cap, a search is refused with a `400`: at about 6 to 10 million candidate traces at 512 MiB held in memory (before 26.10, or where a profile forbids spilling), about 5 times as many once spilled (16 bytes an id) ([Memory on ClickHouse](/features/traces#memory-on-clickhouse)). Lower it on a server with less memory to give a query; raise it for speed where memory is plentiful (a search that fits under it doesn't spill its sort or aggregation, and its candidates' set spills later, unless the server's own threshold is lower). `0` sends no limit, so the server's own settings decide (its profile, or ClickHouse's defaults: from 25.1, once the query uses half the memory free when it starts). Otherwise at least `1048576` (1 MiB). Before ClickHouse 26.9, an aggregation of fewer than 10,000 keys (a few thousand traces with long root names, a few operations' latencies) spills only once the query has grown to twice this, or to half the user's memory cap or a quarter of the server's memory limit (or of nine tenths of its container's memory) where that is less, and as the server's defaults have it where that is no further than this, with a warning at startup ([Spilling](#supported-clickhouse-versions) below). Read at startup |
| `Storage:ClickHouse:ServicePerformanceSpillBytes` | `536870912` | The same for the [service performance](/features/service-performance#how-it-s-computed) queries: the aggregations that keep one copy of each request and gather the rows, and the sort that ranks them |
| `Storage:ClickHouse:ServiceMapSpillBytes` | `536870912` | The same for the [service map](/features/service-map#how-calls-are-found): its aggregations and the sort under its window |
| `Storage:ClickHouse:SpilledSortBlockBytes` | `1048576` | Size of the blocks a spilled sort writes and merges back (`prefer_external_sort_block_bytes`; at least 128 rows a block either way) in trace search, the waterfall, the service map, the ranked service performance lists and metric queries. Merging holds one block per spilled file, so smaller blocks hold less. `0` leaves ClickHouse's default (16 MiB). Otherwise at least `65536` (64 KiB). Read at startup |
| `Storage:ClickHouse:SpillThreads` | `0` | Most threads (`max_threads`) that trace search, the waterfall, the service map and the ranked service performance lists run on. A sort's spill limit is shared among the query's threads, and merging its spilled files back holds about 2 MiB per file, so without a cap the peak grows with the server's cores ([trace search](/features/traces#memory-on-clickhouse)). `0`: as many threads as give each one at least 64 MiB of the read's spill limit, but no fewer than 4 (8 at the default 512 MiB). A positive number: that many threads, whatever the limit; the user's `max_threads` (the server's cores by default) or more turns the cap off. Fewer threads can make a large read slower, whether it spills or not (whether it will is not known beforehand): raise it for speed where memory is plentiful. TellTail never raises a query's threads: it sends the cap only where the user's `max_threads` (read at startup under `Storage:ClickHouse:QuerySettings`, so an operator's `max_threads` there counts; none sent if it couldn't be read, until TellTail restarts) is higher, and not for a read whose spill limit is `0`. A settings profile that refuses `max_threads` gets the read again without it, with the [sort settings' fallback](/features/service-map#how-calls-are-found). Read at startup |
| `Storage:ClickHouse:QuerySettings:<QuerySetting>` | — | ClickHouse settings sent with every read (searches, aggregates, traces, metrics, profiles, alerts, event usage; not the store's reads of system tables), not with writes: `max_threads`, `priority`, `max_execution_time`, `max_memory_usage`, `workload`, a settings `profile` and so on (`Storage:ClickHouse:QuerySettings:max_threads=4`), to keep one [tenant](/operations/tenants#limits)'s queries from crowding out the others'. Where TellTail sets a setting for a read itself, its own value wins. A name written all in capitals (`MAX_THREADS`, as environment variables often are) is sent in lower case; others as written (ClickHouse's names are case-sensitive; user-defined ones may mix cases). Checked at startup with a read of `system.settings` under them: one the server doesn't know, or the user's profile doesn't let it change (a `readonly` user, a constraint), fails startup (a tenant's store: that tenant) with ClickHouse's message. The memory cap read at startup, which spilling is sized against, is read under them. A query stopped at `max_execution_time` gets `503` (`code: query_timeout`), one past `max_memory_usage` (after spilling) `400` (`code: range_too_large`), and one stopped because the user's or the server's memory is used up (`max_memory_usage_for_user`, other queries) `503` (`code: busy`, `Retry-After: 5`). Other limits (`max_rows_to_read`, `max_bytes_to_read`, `max_result_rows`, ...) fail the query as a server error; an `*_overflow_mode` (or `*_overflow_mode_leaf`) other than `throw` (`break`, `any`), `limit` or `offset`, or a row filter (`additional_table_filters`, `additional_result_filter`, unless empty), which would cut results and alert rules' counts short without saying so, fails startup, whether named here or set by a profile. Parameters of ClickHouse's HTTP interface (`database`, `user`, `role`, `query_id`, `session_id`, `default_format`, `stacktrace`, `param_*`, ...) aren't settings and fail startup too: the connection string names the database and the user. A server error of the moment during the startup check (too many queries, the server's memory, network) fails startup as it is, not as a refused setting; one past a `max_memory_usage` or `max_execution_time` set here (or by a `profile` here) names them. The check runs only when `QuerySettings` are set: a ClickHouse user whose own profile cuts reads short starts without them, and fails once any are added. Other settings that change what a read returns without an error (`transform_null_in`, `join_use_nulls`, `use_query_cache`, ...) aren't checked: they are the operator's to answer for. Quotas aren't settings: put them on the ClickHouse user |

### Supported ClickHouse versions

ClickHouse 24.3 or later (CI tests 25.8 and later; 24.3 to 25.7 are expected to work but aren't tested, beyond CI opening a store on 24.3 and 24.8 and reading its memory limit). TellTail sends no JSON type settings (`output_format_binary_write_json_as_string`, `input_format_binary_read_json_as_string`), which releases from before them refuse (24.3 and 24.8 among them): until #357 the ClickHouse driver sent them with every query, so no query ran there. For every change, CI runs the storage conformance suite (every kind of query the store answers, checked against the embedded store and live tail) on ClickHouse 25.8, 26.9 and 26.11, and on data migrated from the embedded store to 25.8 and 26.11.

- **26.1 and later** refuse a request of more than 1,000 fields (`http_max_fields`, a server setting). Each value a filter compares with, and each property path it reads, is a field of its own, as is each setting (`set_...`) and role the connection string adds, each setting a read sends (five on every read, plus one for each `Storage:ClickHouse:QuerySettings` entry; a trace search up to thirteen more, a heavy one fourteen) and the driver's own fields (up to 10). So past about 980 bound values and paths (fewer with such settings or roles) TellTail sends the values the filter reads least in arrays, a few to each, still bound (never written into the query text). A filter and [selected signals](/features/live-tail-signals#size-limit) of the most different values the term cap allows (about 10,000) take arrays of 16.
- **Spilling:** when it starts, TellTail reads six of the user's settings from `system.settings`, under `Storage:ClickHouse:QuerySettings` so a profile or cap set there counts (`max_threads` among them, for the [thread cap](#storage) of the reads that spill), and the server's memory limit (`max_server_memory_usage`) from `system.server_settings`, or nine tenths of its cgroup's memory (`CGroupMemoryTotal` in `system.asynchronous_metrics`: a container's memory limit) where that is lower, as the server takes by default. ClickHouse 24.3 in a container capped at 2 GiB showed the host's memory (14.9 GB) as `max_server_memory_usage`, and enforces it; 24.8 and later read the container's limit themselves. With `optimize_limit_by_in_order` on (26.8 and later), [trace search](/features/traces#memory-on-clickhouse) and the waterfall keep each span's first copy with `LIMIT 1 BY`, which then streams; without it, with a window over the sorted spans (and `query_plan_enable_multithreading_after_window_functions = 0`), since `LIMIT 1 BY` there holds a key per span. Without `use_aggregation_memory_tracker` on (before 26.9; 26.8 has it, off), trace search, the service map and the service performance rankings also send `group_by_two_level_threshold = 10000` and `group_by_two_level_threshold_bytes` at twice the query's limit, so their aggregations spill in batches of keys rather than after every block once the query is over its limit, until it has grown to twice its limit, or to half the user's memory cap (the lower of `max_memory_usage` and `max_memory_usage_for_user` set, the other two settings read) or a quarter of the server's memory limit, shared with every query, where that is less: an aggregation's memory grows in steps of up to as much again as it holds. Where that is no further than the query's limit (a cap up to twice it, or a server limit up to four times), or at a limit of `0`, they send none, and the server's defaults decide, as before. A user that may read neither `system.server_settings` nor `system.asynchronous_metrics` goes by its caps alone. At the default 512 MiB that means no batches on a server whose limit is 2 GiB or less, a server with 2 GiB of memory included: there a 10-million-span search took 6.4 to 16.8 s against 3.0 to 4.2 s with batches until twice the limit (peaking at 690 to 864 MiB either way, on 25.8 with 2 GiB and 4 cores). A third or half of the server's limit would keep them there, and was measured: on searches of wide keys a third was no better than no batches and half worse ([Memory on ClickHouse](/features/traces#small-servers)). Lower the spill limits to keep them: TellTail warns at startup when the batches are off, naming the limits and the value at or below which they run until twice the limit (the server's limit over eight: about 230 MiB on a server with 2 GiB, a 1.8 GiB limit; or a quarter of the user's memory cap where that is less; where that is under 1 MiB, the least limit TellTail takes, 1 MiB, with which they run until the room instead, and no warning where the room is 1 MiB or less). Either way the results are the same. The settings are read once (within 10 s; a server that doesn't answer gets the window and the batches, and no thread cap until TellTail restarts): after an upgrade past 26.8 or 26.9, restart TellTail to use what the new version does better, and after changing the user's memory caps, its `max_threads` or the server's memory or cores. Behind a load balancer they come from whichever server answers. TellTail logs what it found at startup (the cgroup's memory too), with a warning if the settings couldn't be read, a spill limit is at or above the user's memory cap or the server's memory limit (those queries would reach it before they spill), or the room under them turns a spill limit's key batches off (above; not where the settings couldn't be read, since the room then comes from defaults rather than the user's caps). A server or settings profile that refuses the batch settings or the window one gets the query again without them (the two batch settings go together), with the same fallback as the [sort settings](/features/service-map#how-calls-are-found): the same results, with more memory.
- **The old analyzer:** heavy [trace searches](/features/traces#trace-list) ask for it (`allow_experimental_analyzer = 0`). 26.9 refuses that setting (code 452, `SETTING_CONSTRAINT_VIOLATION`), and TellTail runs the search again without it. 26.10 removed the old analyzer: 26.11 takes the setting and runs the search on the new analyzer all the same. A server or settings profile that refuses it on any version is handled as 26.9 is.
- A whole number of 2^64 to 1e21 in size in an attribute (such as `1e20`) is a number on every version: ClickHouse writes it back as plain digits, which up to 25.x it can't parse and from 26.x reads as a string, and TellTail reads both as the number, in nested objects and arrays too.
- **Data migrated to 26.1 or later by a build from before #327** ([`migrate events`](/operations/migration)): attributes holding a whole number beyond 64 bits (such as `18446744073709551616`) were copied as plain digits, which those releases read as text, so such a value compares and groups as text. Ingest, and migrations since, write it as a number. To rewrite the rows copied before, run this once for each of `events`, `spans` and `metric_points` (it adds `.0` to each such number, which reads as the same number, and writes a number beyond the largest double, one of more than 309 digits, or of 309 digits and above the largest double, or one such as `1e400`, as the largest double of its sign, as ingest does. These are the numbers ingest writes, though not always as the same text: ingest writes 2^64 as `1.8446744073709552E+19`, this update as `18446744073709551616.0`. It reads the whole table and rewrites only rows that hold such a number (told by its digits, not by parsing it as a float, which may round the largest double past itself), so running it again changes nothing. The update runs in the background: see `system.mutations`):

  ```sql
  ALTER TABLE events UPDATE attributes = arrayStringConcat(arrayMap(t -> if(match(t, '^-?[0-9]') AND arrayMap(p -> arrayMap(d -> replaceRegexpOne(replaceRegexpOne(d, '^0+', ''), '0+$', '') != '' AND arrayMap(x -> x > 308 OR (x = 308 AND replaceRegexpOne(replaceRegexpOne(d, '^0+', ''), '0+$', '') > '179769313486231570814527423731704356798070567525844996598917476803157260780028538760589558632766878171540458953514382464234321326889464182768467546703537516986049910576551282076245490090389328944075868508455133942304583236903222948165808559332123348274797826204144723168738177180919299881250404026184124858368'), [toInt64(length(splitByChar('.', p[1])[1])) - 1 - (toInt64(length(d)) - toInt64(length(replaceRegexpOne(d, '^0+', '')))) + if(length(replaceRegexpOne(p[2], '^[+-]?0*', '')) > 18, 1000000000000000000, toInt64OrZero(replaceRegexpOne(p[2], '^[+-]?0*', ''))) * if(startsWith(p[2], '-'), -1, 1)])[1], [replaceOne(p[1], '.', '')])[1], [splitByRegexp('[eE]', if(startsWith(t, '-'), substring(t, 2), t))])[1], concat(if(startsWith(t, '-'), '-', ''), '1.7976931348623157E+308'), if(match(t, '^-?[0-9]{19,}$') AND if(startsWith(t, '-'), isNull(toInt64OrNull(t)), isNull(toUInt64OrNull(t))), concat(t, '.0'), t)), extractAll(attributes, '"(?:[^"\\\\]|\\\\.)*"|-?[0-9][0-9.eE+-]*|[^"0-9-]+'))) WHERE match(attributes, '[:,\\[]\\s*(?:-[0-9]{19}|[0-9]{20}|-?[0-9][0-9.]*[eE]\\+?[0-9]{3})') AND arrayExists(t -> match(t, '^-?[0-9]') AND ((match(t, '^-?[0-9]{19,}$') AND if(startsWith(t, '-'), isNull(toInt64OrNull(t)), isNull(toUInt64OrNull(t)))) OR arrayMap(p -> arrayMap(d -> replaceRegexpOne(replaceRegexpOne(d, '^0+', ''), '0+$', '') != '' AND arrayMap(x -> x > 308 OR (x = 308 AND replaceRegexpOne(replaceRegexpOne(d, '^0+', ''), '0+$', '') > '179769313486231570814527423731704356798070567525844996598917476803157260780028538760589558632766878171540458953514382464234321326889464182768467546703537516986049910576551282076245490090389328944075868508455133942304583236903222948165808559332123348274797826204144723168738177180919299881250404026184124858368'), [toInt64(length(splitByChar('.', p[1])[1])) - 1 - (toInt64(length(d)) - toInt64(length(replaceRegexpOne(d, '^0+', '')))) + if(length(replaceRegexpOne(p[2], '^[+-]?0*', '')) > 18, 1000000000000000000, toInt64OrZero(replaceRegexpOne(p[2], '^[+-]?0*', ''))) * if(startsWith(p[2], '-'), -1, 1)])[1], [replaceOne(p[1], '.', '')])[1], [splitByRegexp('[eE]', if(startsWith(t, '-'), substring(t, 2), t))])[1]), extractAll(attributes, '"(?:[^"\\\\]|\\\\.)*"|-?[0-9][0-9.eE+-]*|[^"0-9-]+'))
  ```

## Metadata

| Key | Default | Meaning |
| --- | --- | --- |
| `Metadata:Provider` | `Sqlite` | Where users, keys, settings, alerts and dashboards live: `Sqlite` (`telltail.db` in the data folder) or `Postgres` |
| `Metadata:ConnectionString` | — | PostgreSQL connection string, for `Postgres`. Never logged |

## Ingest

| Key | Default | Meaning |
| --- | --- | --- |
| `Ingest:RequireApiKey` | `true` | Ingest needs an API key with ingest permission. `false` accepts requests without a key (a key that is sent is still checked) |
| `Ingest:OtlpGrpcUrl` | `http://*:4317` | OTLP/gRPC listener (HTTP/2 only, beside the HTTP URLs; read at startup). Empty turns gRPC ingest off. Its port must differ from the HTTP ports. With `Kestrel:Endpoints` configured, it is added to them as one more endpoint; a configured endpoint on its port serves gRPC instead when it can (same scheme; `Protocols` with HTTP/2 but not HTTP/1 over http, or with HTTP/2 over https), on that endpoint's address, else startup fails |
| `Ingest:QueueCapacity` | `50000` | Most records (events, spans, metric data points, profile samples) waiting to be stored. A request that would exceed it gets `429` + `Retry-After`; one with more records than this gets `413` (gRPC `RESOURCE_EXHAUSTED`), refused before the rest of its records are built (OTLP logs, traces and metrics: counted on its bytes, before it is parsed) |
| `Ingest:OtlpMaxExpansion` | `20` | Most an OTLP request (logs, traces, metrics, profiles; HTTP and gRPC) may take in memory once parsed, as a multiple of its body (decompressed), and at least 64 MiB. Worked out on the request's bytes before it is parsed; one past it gets `413` (gRPC `RESOURCE_EXHAUSTED`). Estimated as the request will be held, so it is at most this times the body, above the floor. SDK telemetry takes 4 to 17 times its size; some shapes with tiny keys and large profiles more than 20, and many tiny nested values 25 to 80 times. Refusals are counted in `telltail.ingest.requests.too_large_to_parse` and logged; a refused client should send smaller requests, or raise this ([details](/ingest/otlp#memory-while-parsing)). `0` turns the check off |
| `Ingest:BatchSize` | `5000` | The writer commits once it holds this many records (requests are never split) |
| `Ingest:BatchDelay` | `00:00:00.05` | Longest the writer waits for more records before committing a smaller batch (at most 1 minute) |
| `Ingest:RetryAfter` | `00:00:01` | `Retry-After` sent when the queue is full (whole seconds, at least 1) |
| `Ingest:MaxRecordsPerSecond` | `0` | Most records (events, spans, metric data points, profile samples) taken in per second on this node, from every ingest path. A request gets in while the allowance isn't used up, then takes its whole size from it, so one larger than a second's allowance isn't refused forever; past it, HTTP ingest gets `429` with `Retry-After` (how long the allowance takes to recover, 1 to 60 seconds), gRPC `UNAVAILABLE`, and listeners, inputs and plugins wait as for a full queue. Counted in `telltail.ingest.requests.throttled` (`limit=records`). HTTP check results count too: one that still can't get in after a few tries (5, `Ingest:RetryAfter` apart) isn't stored, and the check logs a warning. `0`: no limit |
| `Ingest:MaxBytesPerSecond` | `0` | Most request bytes taken in per second on this node by HTTP and gRPC ingest, as sent (compressed). Checked before a request's body is read and taken from the allowance as it is read, like `MaxRecordsPerSecond`, with the same `429` (`limit=bytes`). Listeners, inputs and plugins have the record limit only. `0`: no limit |

### Browser ingest

[Public API keys](/ingest/browser) used from web pages. The rate limits are the defaults; a key can set its own. Limits are counted on each node, so with several nodes behind a load balancer a key gets up to that many times as much.

| Key | Default | Meaning |
| --- | --- | --- |
| `Ingest:Browser:RequestsPerMinute` | `6000` | Requests a minute one public key takes from all clients together (1 to 1000000). Over it: `429` + `Retry-After` |
| `Ingest:Browser:ClientRequestsPerMinute` | `120` | Requests a minute one public key takes from one client address, an IPv6 client's whole /64 (1 to 1000000). Over it: `429` + `Retry-After` |
| `Ingest:Browser:MaxBodyBytes` | `1048576` | Largest request body a public key may send, in bytes (at least 1024); a larger one gets `413`. Also bounds a body without a `Content-Length` and what a compressed (OTLP or GELF) body expands to |
| `Ingest:Browser:PreflightMaxAge` | `00:10:00` | How long browsers may cache a preflight answer (`Access-Control-Max-Age`, whole seconds; at most 1 day) |

### Syslog

[Syslog](/ingest/syslog) listeners, none by default. Each is `Ingest:Syslog:Listeners:<n>` (`0`, `1`, ...); read at startup. Syslog carries no API key: keep the ports internal.

| Key | Default | Meaning |
| --- | --- | --- |
| `Ingest:Syslog:Listeners:<n>:Protocol` | `Udp` | `Udp`, `Tcp` or `Tls` |
| `Ingest:Syslog:Listeners:<n>:Port` | — | Required. `0` takes any free port (logged at startup) |
| `Ingest:Syslog:Listeners:<n>:Address` | — | IP address to listen on. Unset: every address, IPv6 and IPv4 |
| `Ingest:Syslog:Listeners:<n>:Format` | `Auto` | `Auto` (RFC 5424 when the header has version `1` and a timestamp or `-`, else RFC 3164), `Rfc5424` (or `5424`) or `Rfc3164` (or `3164`) |
| `Ingest:Syslog:Listeners:<n>:TimeZone` | `UTC` | Time zone (IANA or Windows id, e.g. `Europe/Berlin`) of timestamps without an offset: RFC 3164's, and ISO 8601 ones without one |
| `Ingest:Syslog:Listeners:<n>:MinimumLevel` | — | Messages below this level are dropped on arrival |
| `Ingest:Syslog:Listeners:<n>:Properties:<Property>` | — | Added to every event as text, overriding a property of the same name (`Ingest:Syslog:Listeners:0:Properties:site=dc1`) |
| `Ingest:Syslog:Listeners:<n>:MaxMessageSize` | `65536` | Longer messages are cut to this many bytes (480 to 1048576) |
| `Ingest:Syslog:Listeners:<n>:MaxConnections` | `100` | TCP and TLS: more connections at once are closed on arrival |
| `Ingest:Syslog:Listeners:<n>:IdleTimeout` | `01:00:00` | TCP and TLS: a connection that completes no message for this long is closed (at most `49.17:02:47`) |
| `Ingest:Syslog:Listeners:<n>:FirstMessageTimeout` | `00:00:30` | TCP and TLS: while more than half of `MaxConnections` are open, a connection that has completed no message this long after it opened (TLS: after its handshake) is closed, so silent connections can't hold every slot (checked every `FirstMessageTimeout` until its first message). With slots to spare, quiet connections stay until `IdleTimeout`. `IdleTimeout` when shorter |
| `Ingest:Syslog:Listeners:<n>:Certificate:Path` | — | TLS (required): a PFX file, or a PEM certificate when `KeyPath` is set; relative to the content root. Intermediate certificates in the file are sent with it |
| `Ingest:Syslog:Listeners:<n>:Certificate:KeyPath` | — | TLS: the PEM private key file |
| `Ingest:Syslog:Listeners:<n>:Certificate:Password` | — | TLS: the PFX password, or the encrypted PEM key's |
| `Ingest:Syslog:MaxBufferedBytes` | `67108864` | Roughly how much memory (bytes) messages received but not yet queued for storage may take, across listeners, estimated from the parsed messages (at most 10000 messages either way). Past it, TCP and TLS connections stop being read and UDP datagrams are dropped. At least the most one message of each listener's `MaxMessageSize` can take once parsed (about 670 KB for 64 KiB) |

### GELF

[GELF](/ingest/gelf) listeners, none by default. Each is `Ingest:Gelf:Listeners:<n>` (`0`, `1`, ...); read at startup. The listeners carry no API key: keep the ports internal. `POST /ingest/gelf` is always on and takes an API key like other ingest.

| Key | Default | Meaning |
| --- | --- | --- |
| `Ingest:Gelf:Listeners:<n>:Protocol` | `Udp` | `Udp` (plain, GZIP or ZLIB, chunked or not), `Tcp` (NUL-delimited) or `Tls` |
| `Ingest:Gelf:Listeners:<n>:Port` | — | Required. `0` takes any free port (logged at startup) |
| `Ingest:Gelf:Listeners:<n>:Address` | — | IP address to listen on. Unset: every address, IPv6 and IPv4 |
| `Ingest:Gelf:Listeners:<n>:MinimumLevel` | — | Messages below this level are dropped on arrival |
| `Ingest:Gelf:Listeners:<n>:Properties:<Property>` | — | Added to every event as text, overriding a property of the same name (`Ingest:Gelf:Listeners:0:Properties:cluster=prod`) |
| `Ingest:Gelf:Listeners:<n>:MaxMessageSize` | `131072` for Udp, 1048576 for Tcp and Tls | Larger messages are dropped: decompressed, and for a chunked UDP message also its chunks together (1024 to 8388608) |
| `Ingest:Gelf:Listeners:<n>:MaxConnections` | `100` | TCP and TLS: more connections at once are closed on arrival |
| `Ingest:Gelf:Listeners:<n>:IdleTimeout` | `01:00:00` | TCP and TLS: a connection that completes no message for this long is closed (at most `49.17:02:47`) |
| `Ingest:Gelf:Listeners:<n>:FirstMessageTimeout` | `00:00:30` | TCP and TLS: while more than half of `MaxConnections` are open, a connection that has completed no message this long after it opened (TLS: after its handshake) is closed (checked every `FirstMessageTimeout` until its first message). With slots to spare, quiet connections stay until `IdleTimeout`. `IdleTimeout` when shorter |
| `Ingest:Gelf:Listeners:<n>:Certificate:Path` | — | TLS (required): a PFX file, or a PEM certificate when `KeyPath` is set; relative to the content root. Intermediate certificates in the file are sent with it |
| `Ingest:Gelf:Listeners:<n>:Certificate:KeyPath` | — | TLS: the PEM private key file |
| `Ingest:Gelf:Listeners:<n>:Certificate:Password` | — | TLS: the PFX password, or the encrypted PEM key's |
| `Ingest:Gelf:MaxBufferedBytes` | `67108864` | Like `Ingest:Syslog:MaxBufferedBytes`, for the GELF listeners (a budget of their own). At least the most one message of each listener's `MaxMessageSize` can take once parsed (about 1.8 MB for 128 KiB, 13.7 MB for 1 MiB) |
| `Ingest:Gelf:HttpMaxMessageSize` | `1048576` | `POST /ingest/gelf`: the largest message (decompressed) in bytes; a larger one gets `413` (1024 to 8388608) |

### Kafka

[Kafka](/ingest/kafka) consumers, none by default. Each is `Ingest:Kafka:Consumers:<n>` (`0`, `1`, ...); read at startup. Every node runs every consumer, and the consumer group spreads the partitions over them.

| Key | Default | Meaning |
| --- | --- | --- |
| `Ingest:Kafka:Consumers:<n>:Name` | — | Required: names the consumer in metrics, health and logs (at most 100 letters, digits, `.`, `_` or `-`; unique, ignoring case) |
| `Ingest:Kafka:Consumers:<n>:BootstrapServers` | — | Required: brokers to connect to first, comma-separated `host:port` |
| `Ingest:Kafka:Consumers:<n>:Topics` | — | Required: comma-separated topic names; one starting with `^` is a regular expression of names |
| `Ingest:Kafka:Consumers:<n>:GroupId` | — | Consumer group. Nodes with the same group share the partitions; offsets are committed to it. Unset: `telltail-<Name>`. Consumers sharing one must not share topics. Set one per deployment when deployments share a Kafka cluster |
| `Ingest:Kafka:Consumers:<n>:Format` | `Json` | What a message holds: `Json` (JSON lines, CLEF or generic), `Clef`, `Text` (one event), `OtlpProtobuf` or `OtlpJson` (an OTLP logs request) |
| `Ingest:Kafka:Consumers:<n>:ApiKey` | — | Token of an API key with ingest permission to ingest as (its level, properties, pipeline, filters and redaction). Unset: only the global ones apply |
| `Ingest:Kafka:Consumers:<n>:StartOffset` | `Latest` | Where a partition starts when the group has no committed offset: `Latest` (new messages) or `Earliest` (all the topic holds) |
| `Ingest:Kafka:Consumers:<n>:MaxBatchMessages` | `1000` | Messages stored (then committed) together at most (1 to 100000) |
| `Ingest:Kafka:Consumers:<n>:MaxBatchDelay` | `00:00:01` | Longest a batch waits for more messages after its first (at most 1 minute) |
| `Ingest:Kafka:Consumers:<n>:MaxMessageBytes` | `4194304` | A larger message is counted as malformed and skipped (1 to 268435456). The client's `receive.message.max.bytes` is raised to at least this + 1 MiB |
| `Ingest:Kafka:Consumers:<n>:SecurityProtocol` | `Plaintext` | `Plaintext`, `Ssl`, `SaslPlaintext` or `SaslSsl` |
| `Ingest:Kafka:Consumers:<n>:SaslMechanism` | `Plain` | With SASL: `Plain`, `ScramSha256` or `ScramSha512` |
| `Ingest:Kafka:Consumers:<n>:SaslUsername` | — | With SASL (required) |
| `Ingest:Kafka:Consumers:<n>:SaslPassword` | — | With SASL (required). Never logged |
| `Ingest:Kafka:Consumers:<n>:CaPath` | — | With TLS: a PEM file of CA certificates to trust instead of the system's; relative to the content root |
| `Ingest:Kafka:Consumers:<n>:Properties:<Property>` | — | Added to every event as text, overriding a property of the same name |
| `Ingest:Kafka:Consumers:<n>:Settings:<Setting>` | — | Other client settings by their librdkafka names (`Settings:client.rack=a`). Settings the consumer manages (security, group and membership, offsets) are refused at startup, as are names and values the client refuses |

### Object storage

[Object storage](/ingest/object-storage) inputs, none by default. Each is `Ingest:S3:Buckets:<n>` (`0`, `1`, ...); read at startup. Only the leader reads.

| Key | Default | Meaning |
| --- | --- | --- |
| `Ingest:S3:Buckets:<n>:Name` | — | Required: names the input in metrics, health and logs, and keys its saved progress (at most 100 letters, digits, `.`, `_` or `-`; unique, ignoring case) |
| `Ingest:S3:Buckets:<n>:Bucket` | — | Required: the bucket to read |
| `Ingest:S3:Buckets:<n>:Prefix` | — | Read only keys starting with this (`app/`). Inputs on one bucket must not overlap (one prefix starting with another) |
| `Ingest:S3:Buckets:<n>:ServiceUrl` | — | An S3-compatible service's URL (`https://minio.internal:9000`), with no user name or password. Unset: AWS S3 |
| `Ingest:S3:Buckets:<n>:Region` | — | Region. Unset: from the AWS environment for AWS, `us-east-1` with `ServiceUrl` |
| `Ingest:S3:Buckets:<n>:ForcePathStyle` | `false` | Address the bucket in the path rather than the host name, as most self-hosted services need |
| `Ingest:S3:Buckets:<n>:AccessKeyId` | — | Access key, with `SecretAccessKey`. Unset: AWS's usual credential sources (environment, profile, instance or pod role) |
| `Ingest:S3:Buckets:<n>:SecretAccessKey` | — | Secret key. Never logged |
| `Ingest:S3:Buckets:<n>:Format` | `Json` | What a line is: `Json` (CLEF or generic JSON), `Clef` or `Text` |
| `Ingest:S3:Buckets:<n>:Compression` | `Auto` | `Auto` (gzip when the key ends `.gz` or the object says gzip), `None` or `Gzip` |
| `Ingest:S3:Buckets:<n>:ApiKey` | — | Token of an API key with ingest permission to ingest as. Unset: only the global pipeline, filters and redaction apply |
| `Ingest:S3:Buckets:<n>:StartFrom` | `Now` | When the input first starts: `Now` skips objects last modified before then (the service's time, or the server's less 5 minutes), `Beginning` reads them all |
| `Ingest:S3:Buckets:<n>:PollInterval` | `00:01:00` | How often the bucket is listed (1 second to 1 day) |
| `Ingest:S3:Buckets:<n>:AfterRead` | `Keep` | What happens to a read object: `Keep`, `Delete` or `Move` (to `MoveToPrefix`) |
| `Ingest:S3:Buckets:<n>:MoveToPrefix` | — | With `AfterRead=Move` (required): the prefix that replaces `Prefix` in a moved object's key; must not overlap `Prefix`, another input's prefix or another input's `MoveToPrefix` (neither starting with the other) |
| `Ingest:S3:Buckets:<n>:MaxLineBytes` | `1048576` | A longer line is cut (text) or skipped (JSON, CLEF) (1 to 16777216) |
| `Ingest:S3:Buckets:<n>:MaxObjectBytes` | `10737418240` | An object is read up to this many bytes (decompressed), then given up as unreadable |
| `Ingest:S3:Buckets:<n>:Properties:<Property>` | — | Added to every event as text, overriding a property of the same name |

## Enrichment

The GeoIP databases the [`geoip` processor](/ingest/enrichment#ip-geolocation-geoip) looks addresses up in. Each node reads its own files.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enrichment:GeoIp:CityDatabase` | — | A MaxMind DB (`.mmdb`) city or country database (GeoLite2, DB-IP Lite, or their commercial versions); relative to `Storage:DataPath`, or absolute |
| `Enrichment:GeoIp:AsnDatabase` | — | A MaxMind DB ASN database; relative to `Storage:DataPath`, or absolute |
| `Enrichment:GeoIp:CheckInterval` | `00:01:00` | How often the files are checked for changes (size and modification time) and read again when they changed (1 second to 1 day) |

## Forwarding

[Event forwarding](/operations/forwarding) to the outputs set up under **Settings › Forwarding**. Each node forwards the events it stored itself, from its own queues under `<Storage:DataPath>/forwarding`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Forwarding:Enabled` | `true` | This node forwards events to the outputs. `false` keeps the outputs (and their queues) but forwards nothing from this node |
| `Forwarding:MaxQueueBytes` | `268435456` | Most disk space each output's queue takes on this node (bytes, at least `1048576`: 1 MiB), possibly over by about one segment file (an eighth of it, at most 16 MiB) plus one write. Beyond it the oldest queued events are dropped and counted; ingest never waits |
| `Forwarding:MaxBatchEvents` | `1000` | Most events in one request to an output |
| `Forwarding:MaxBatchBytes` | `4194304` | Most event bytes (as queued) in one request; a larger single event is sent alone |
| `Forwarding:RequestTimeout` | `00:00:30` | A request that takes longer is abandoned and retried |
| `Forwarding:RetryDelay` | `00:00:01` | Wait before the first retry of a failed request (more than zero); it doubles per failure, with jitter, up to `MaxRetryDelay` |
| `Forwarding:MaxRetryDelay` | `00:05:00` | Longest wait between retries, also when the receiver's `Retry-After` asks for longer |

## Query

| Key | Default | Meaning |
| --- | --- | --- |
| `Query:Timeout` | `00:00:30` | Longest a search, aggregate, trace or autocomplete query (or a whole event export) may run before it is stopped (`503`, `code: query_timeout`; an export already downloading is cut off instead). Zero or less: no limit. Under `Query:MaxConcurrent`, time spent waiting for a turn counts too. On ClickHouse a stopped query is also killed on the server, as is one the connection string's own `Timeout` cuts off first, and its response stops being read (and its connection closed) even if the response has stalled; one ClickHouse stops at a `max_execution_time` in `Storage:ClickHouse:QuerySettings` is answered the same way |
| `Query:AlertTimeout` | `00:00:10` | Longest an alert rule's query may run; a timeout is recorded as a rule error. Zero or less: no limit |
| `Query:MaxRange` | — | Widest `from`/`to` range a search, aggregate or trace list may cover (`400`, `range_too_large`). When set, requests must give `from` (no `from` is all time, so it is refused). Unset: any range |
| `Query:MaxConcurrent` | `0` | Most queries the read endpoints (search, aggregates and `POST /api/query`, traces, metrics, profiles, autocomplete, exports, ...) run at once on this node; also the changes that read events first (pinning an event, an error group's status, an alert rule's preview). One more waits for a turn, and the wait counts against `Query:Timeout`: one not let in by then gets `503`, `code: busy`, with `Retry-After: 1`. An export holds its turn until it is downloaded, and a rate change analysis takes one turn for all its queries (and holds it while it waits for one of the analyses that run at once). Live tail, alert rules, reports, rollups and the assistant's explain (which reads one event or trace) don't take turns. With `Query:Timeout` at zero or less a query waits for its turn as long as it takes. `0`: no limit |
| `Query:MaxRows` | `10000` | Most rows one query returns; lowers the built-in caps (1000 events per page, 10000 aggregate rows, 1000 traces, 10000 spans per trace). Also the most events one export (`GET /api/events/export`) holds |
| `Query:Properties:SampleSize` | `1000` | Autocomplete learns attribute names and values from this many newest events (1 to 1000) |
| `Query:Properties:CacheDuration` | `00:01:00` | How long that sample is reused |

## Auth

Read at startup; changes need a restart. See [Security](/operations/security).

| Key | Default | Meaning |
| --- | --- | --- |
| `Auth:Enabled` | `true` | `false` opens every API and skips setup and sign-in (local development only; ingest keys unaffected) |
| `Auth:LoginAttemptsPerMinute` | `10` | Setup and sign-in attempts allowed per client address per minute; an IPv6 /64 gets ten times this, shared by its addresses (see [rate limits](/operations/security#sign-in-rate-limits)). SAML and Windows sign-in have their own limits, three times this: starting SAML sign-in and its assertion consumer each take one, and so does each step of a Windows handshake |
| `Auth:RequireHttps` | `false` | `true` takes UI and API requests over HTTPS only: plain HTTP is redirected (or refused with `403` when no HTTPS port is known), HTTPS responses send HSTS, and sign-in cookies are `Secure`. Ingest and `/health/*` stay on plain HTTP. See [HTTPS](/operations/security#https) |
| `Auth:Oidc:Authority` | — | OIDC issuer URL. Setting it turns single sign-on on |
| `Auth:Oidc:ClientId` | — | Client id at the provider |
| `Auth:Oidc:ClientSecret` | — | Client secret (optional for public clients, which rely on PKCE) |
| `Auth:Oidc:Scope` | `openid profile email` | Space-separated scopes requested |
| `Auth:Oidc:CallbackPath` | `/api/auth/oidc/callback` | Redirect URI path registered at the provider |
| `Auth:Oidc:DisplayName` | `single sign-on` | Sign-in button text: "Sign in with …" |
| `Auth:Oidc:RequireHttpsMetadata` | `true` | `false` only for a provider on plain HTTP in local testing |
| `Auth:Oidc:AutoProvision` | `false` | Create unknown users on their first sign-in |
| `Auth:Oidc:DefaultRole` | `Viewer` | Role for new users and for mapped users whose claim matches nothing |
| `Auth:Oidc:RoleClaim` | `groups` | ID token claim holding groups or roles |
| `Auth:Oidc:Roles:<Role>` | — | List of claim values granting `Admin`, `Editor` or `Viewer` (`Auth:Oidc:Roles:Admin:0=telltail-admins`). When set, the provider owns the roles of its users |
| `Auth:Ldap:Url` | — | Directory server, `ldaps://host[:port]` or `ldap://host[:port]`. Setting it turns LDAP sign-in on. See [Directory sign-in](/operations/security#directory-sign-in-ldap) |
| `Auth:Ldap:StartTls` | `false` | Upgrade an `ldap://` connection with StartTLS before binding |
| `Auth:Ldap:AllowUnencrypted` | `false` | Allow `ldap://` without StartTLS, which sends passwords in clear text (testing only) |
| `Auth:Ldap:BindDn` | — | DN of the service account that searches for users. Unset: search anonymously |
| `Auth:Ldap:BindPassword` | — | The service account's password (or use `BindPasswordFile`) |
| `Auth:Ldap:BindPasswordFile` | — | File holding the service account's password (relative to the content root), read at each sign-in |
| `Auth:Ldap:SearchBase` | — | Where users are searched for (required) |
| `Auth:Ldap:UserFilter` | `(uid={0})` | Finds the user's entry; `{0}` is the typed user name, escaped. Checked at startup to be one filter in balanced parentheses. Active Directory: `(&(objectCategory=person)(objectClass=user)(sAMAccountName={0}))` (without `objectCategory=person`, computer accounts match too) |
| `Auth:Ldap:UserNameAttribute` | `uid` | Attribute giving a new user's TellTail user name. Active Directory: `sAMAccountName` |
| `Auth:Ldap:EmailAttribute` | `mail` | Attribute giving a new user's email |
| `Auth:Ldap:MemberOfAttribute` | `memberOf` | Attribute on the user's entry listing their groups' DNs (unless `GroupSearchBase` is set) |
| `Auth:Ldap:GroupSearchBase` | — | Set: find the user's groups by searching here with `GroupFilter` instead |
| `Auth:Ldap:GroupFilter` | `(member={0})` | Finds the user's groups; `{0}` is the user's DN, `{1}` their user name, both escaped. Checked at startup like `UserFilter` |
| `Auth:Ldap:Timeout` | `00:00:10` | Longest connecting and each search may take (at least 1 millisecond); on Linux each bind and StartTLS too (it sets the OpenLDAP client's timeouts). A whole sign-in (connect, binds, searches) is given up after three times this and answers `503` (on Windows a bind isn't bounded by it otherwise) |
| `Auth:Ldap:MaxConcurrentSignIns` | `16` | Most sign-ins waiting for the directory at once (each holds a thread); further sign-ins answer `503` at once until one ends |
| `Auth:Ldap:DisplayName` | `directory` | Login page: "Use your TellTail or … account" |
| `Auth:Ldap:PasswordSignIn` | `true` | Directory accounts sign in with their password on the login form. `false`: the directory only serves `Auth:Windows:LdapGroups` lookups (recommended when the form isn't needed: wrong passwords on it are binds that count toward the directory's own lockout) |
| `Auth:Ldap:AutoProvision` | `false` | Create unknown users on their first sign-in |
| `Auth:Ldap:LinkLocalUsers` | `false` | Link a local user whose user name equals the directory account's only `UserNameAttribute` value exactly (ignoring ASCII case) to that account the first time it signs in (their TellTail password is removed). Never links an Admin. Until linked, their sign-ins send the typed password to the directory first |
| `Auth:Ldap:DefaultRole` | `Viewer` | Role for new users and for mapped users whose groups match nothing; `none` refuses them |
| `Auth:Ldap:Roles:<Role>` | — | List of groups (DNs, recommended, or group names) granting `Admin`, `Editor` or `Viewer` (`Auth:Ldap:Roles:Admin:0=cn=telltail-admins,ou=groups,dc=example,dc=com`). A name matches a group of that name in any OU, so startup warns about it. When set, the directory owns the roles of its users |
| `Auth:Saml:IdpMetadataUrl` | — | HTTPS URL of the identity provider's SAML metadata (entity ID, single sign-on URL, signing certificates). Setting it, or `IdpSsoUrl`, turns SAML sign-in on. See [SAML sign-in](/operations/security#single-sign-on-saml) |
| `Auth:Saml:IdpMetadataRefreshInterval` | `01:00:00` | How long fetched metadata is used before it is fetched again; a failed fetch keeps the last good one (with none, sign-in fails at once) and is retried after a minute, not sooner. A signature no known certificate verifies fetches it early, at most once a minute, to pick up a rotated certificate |
| `Auth:Saml:IdpEntityId` | — | The identity provider's entity ID (the `Issuer` of its responses). Required without metadata; with it, checked against the metadata's, and required when the metadata URL serves an `EntitiesDescriptor` aggregate (it picks the identity provider's entry) |
| `Auth:Saml:IdpSsoUrl` | — | Without metadata: the identity provider's single sign-on URL (HTTP-Redirect binding) |
| `Auth:Saml:IdpCertificate` | — | The identity provider's signing certificate(s): PEM (several for a rollover) or base64 DER. Required without metadata; with it, trusted instead of the metadata's certificates |
| `Auth:Saml:IdpCertificateFile` | — | File holding `IdpCertificate` (PEM or DER), relative to the content root |
| `Auth:Saml:BaseUrl` | — | TellTail's public URL as browsers reach it, such as `https://telltail.example.com` (required). The assertion consumer is `{BaseUrl}/api/auth/saml/acs` |
| `Auth:Saml:EntityId` | — | TellTail's entity ID at the identity provider. Unset: `{BaseUrl}/api/auth/saml/metadata` |
| `Auth:Saml:DisplayName` | `SAML single sign-on` | Sign-in button text: "Sign in with …" |
| `Auth:Saml:NameIdFormat` | `urn:oasis:names:tc:SAML:2.0:nameid-format:persistent` | NameID format asked for, and the only one accepted; empty asks for none and accepts any (the identity provider's choice), and then the same NameID value in two formats maps to one user. Transient NameIDs are always refused |
| `Auth:Saml:AllowUnspecifiedNameIdFormat` | `false` | Also accept a NameID with no format, or `urn:oasis:names:tc:SAML:1.1:nameid-format:unspecified`, while `NameIdFormat` is set; only for an identity provider that sends its persistent identifier so |
| `Auth:Saml:UserNameAttribute` | — | Attribute naming new users (unset: their email, else the NameID) and, with `LinkLocalUsers`, matched to local user names (unset: the NameID) |
| `Auth:Saml:EmailAttribute` | `email` | Attribute giving a new user's email |
| `Auth:Saml:RoleAttribute` | `groups` | Attribute holding the user's groups or roles, matched against `Roles` |
| `Auth:Saml:Roles:<Role>` | — | List of `RoleAttribute` values granting `Admin`, `Editor` or `Viewer` (`Auth:Saml:Roles:Admin:0=telltail-admins`). When set, the identity provider owns the roles of its users |
| `Auth:Saml:AutoProvision` | `false` | Create unknown users on their first sign-in |
| `Auth:Saml:LinkLocalUsers` | `false` | Link a local user whose user name equals the assertion's user name exactly (ignoring ASCII case) to that identity the first time it signs in (their TellTail password is removed). Never links an Admin |
| `Auth:Saml:DefaultRole` | `Viewer` | Role for new users and for mapped users whose attribute matches nothing; `none` refuses them (needs `Roles`) |
| `Auth:Saml:ClockSkew` | `00:02:00` | Clock difference allowed with the identity provider when checking an assertion's validity period (at most 10 minutes) |
| `Auth:Saml:AllowSha1` | `false` | Accept SHA-1 signatures and digests, which can be forged with enough effort; only for an identity provider that can't use SHA-256 |
| `Auth:Saml:CertificateFile` | — | PFX file (relative to the content root) with TellTail's own certificate and RSA private key: decrypts encrypted assertions and, with `SignAuthnRequests`, signs sign-in requests. Published in TellTail's metadata |
| `Auth:Saml:CertificatePassword` | — | Password of that PFX file |
| `Auth:Saml:SignAuthnRequests` | `false` | Sign sign-in requests with `CertificateFile` |
| `Auth:Windows:Enabled` | `false` | Turn on [Windows integrated sign-in](/operations/security#windows-integrated-sign-in) (Negotiate: Kerberos, NTLM only with `AllowNtlm`) |
| `Auth:Windows:DisplayName` | `Windows` | Sign-in button text: "Sign in with …" |
| `Auth:Windows:AutoSignIn` | `false` | The login page starts Windows sign-in on its own, once: not after a failed attempt or after signing out in that tab |
| `Auth:Windows:AllowNtlm` | `false` | Also accept sign-ins the browser made with NTLM instead of Kerberos (weaker: no mutual authentication, open to relaying). Off, any token that isn't Kerberos (NTLM bare or in SPNEGO) is refused before the handshake, without a challenge |
| `Auth:Windows:UserNameFormat` | `Account` | New users' names, and the name `LinkLocalUsers` compares: `Account` (`alice`) or `Qualified` (`alice@CORP` for `CORP\alice`; a Kerberos principal `alice@CORP.EXAMPLE.COM` as is) |
| `Auth:Windows:AutoProvision` | `false` | Create unknown users on their first sign-in |
| `Auth:Windows:LinkLocalUsers` | `false` | Link a local user whose user name equals the Windows account's (`UserNameFormat`) exactly (ignoring ASCII case) to that account the first time it signs in (their TellTail password is removed). Never links an Admin or a user with another sign-in |
| `Auth:Windows:DefaultRole` | `Viewer` | Role for new users and for mapped users whose groups match nothing; `none` refuses them (needs `Roles`) |
| `Auth:Windows:Roles:<Role>` | — | List of groups granting `Admin`, `Editor` or `Viewer`: SIDs (`S-1-5-21-…`) or `DOMAIN\Group` names from the Windows token (a server on Windows), or with `LdapGroups` directory group DNs or names (`Auth:Windows:Roles:Admin:0=S-1-5-21-…-1107`). `DOMAIN\Group` names are looked up as SIDs (kept 10 minutes; a failed lookup refuses sign-ins for 30 seconds). When set, Windows sign-in owns the roles of its users |
| `Auth:Windows:LdapGroups` | `false` | Look the user up in the `Auth:Ldap` directory (as its service account, no password) and map roles from their groups there; needed on Linux, where a Kerberos ticket carries no groups. The entry must be the account's: on Windows its `objectSid` is the account's SID (Active Directory only), else its DN's `DC=` parts spell the principal's realm. The user is then the directory entry's, shared with LDAP sign-in |
| `Auth:Windows:LdapUserFilter` | `(&(objectCategory=person)(objectClass=user)(sAMAccountName={0}))` | Finds the user's directory entry for `LdapGroups`: `{0}` is the account name (`alice`), `{1}` the name as signed in (`CORP\alice` or `alice@CORP.EXAMPLE.COM`), both escaped. Restrictions in `Auth:Ldap:UserFilter` don't apply here |
| `Auth:Windows:Realms` | — | List of Kerberos realms (`CORP.EXAMPLE.COM`, exactly as written: realms are case-sensitive) and NetBIOS domains (`CORP`, ignoring case) whose accounts may sign in (`Auth:Windows:Realms:0=CORP.EXAMPLE.COM`); others are refused. Unset: with `LdapGroups`, the realm of `Auth:Ldap:SearchBase`'s `DC=` parts, upper-cased, and on Windows the server's domain; without, on Windows the server's domain, or on a server not joined to one its local accounts; otherwise required |
| `Auth:Windows:GroupLookupTimeout` | `00:00:10` | Longest looking up the SID of a `DOMAIN\Group` name in `Roles` may take (it may ask a domain controller) before the sign-in is refused as unavailable; one lookup per name runs at a time, off the request thread. Also bounds looking up a name an [access policy](/operations/access-policies#windows-group-names) lists, when it is saved. Positive, at most `1.00:00:00` (a day) |
| `DataProtection:CertificatePath` | — | PFX file (relative to the content root) whose certificate encrypts new sign-in cookie keys; it must hold the private key |
| `DataProtection:CertificatePassword` | — | Password of that PFX file |

## LiveTail

| Key | Default | Meaning |
| --- | --- | --- |
| `LiveTail:BufferSize` | `1000` | Events held per viewer waiting to be sent; when full the oldest are dropped (and counted) for that viewer only |
| `LiveTail:MaxBatch` | `500` | Most events in one message to a viewer |
| `LiveTail:RecheckInterval` | `00:00:10` | How long a viewer's sign-in is trusted before it is checked again |
| `LiveTail:MaxSubscriptions` | `100` | Most live tails on the server |
| `LiveTail:MaxSubscriptionsPerClient` | `25` | Most live tails one user (all their sessions and access tokens) or one API key holds, so one client can't take every slot; counted on each node (with several nodes, a client may hold this many on each) |

## Cluster

See [Scaling](/operations/scaling).

| Key | Default | Meaning |
| --- | --- | --- |
| `Cluster:Enabled` | `false` | Scaled mode: needs ClickHouse, PostgreSQL and Redis |
| `Cluster:Redis` | — | Redis connection string, e.g. `redis:6379`; carries live tail between nodes |
| `Cluster:NodeName` | — | This node's name in logs (default: the machine name) |
| `Cluster:LeaderCheckInterval` | `00:00:05` | How often a node tries to take the leader lock, and the leader checks it still holds it |

## Tenants

See [Tenants](/operations/tenants). Read at startup.

| Key | Default | Meaning |
| --- | --- | --- |
| `Tenants:Enabled` | `false` | Host several isolated tenants in this server, each at a host name of its own. The server's own data becomes the default tenant's, where it is |
| `Tenants:BaseDomain` | — | The domain tenants are under, e.g. `logs.example.com`: `acme.logs.example.com` is the tenant `acme`, `admin.logs.example.com` the super-admins' console, `logs.example.com` the default tenant. Required while enabled |
| `Tenants:DefaultHosts` | — | More host names of the default tenant (`Tenants:DefaultHosts:0`, ...). The base domain, `localhost` and IP addresses always are; unknown names get `404` |
| `Tenants:RefreshInterval` | `00:00:05` | How often a node reads which tenants there are, for changes made on another one (`00:00:01` to `00:00:30`) |
| `Tenants:MaxTenants` | — | Most tenants there can be. Unset, with the embedded store: as many as `MemoryBytes` each fit in 40% of the machine's memory, at least one; with ClickHouse, no limit |
| `Tenants:MemoryBytes` | `1073741824` | Most memory each tenant's embedded store takes (its `Storage:MemoryBytes`), at least `671088640` (640 MiB) |
| `Tenants:Console:Oidc:Authority` | — | OIDC issuer URL of the super-admins' [single sign-on](/operations/tenants#single-sign-on). Setting it turns it on; the console's own, apart from `Auth:Oidc` |
| `Tenants:Console:Oidc:ClientId` | — | Client id at the provider. Required with `Authority` |
| `Tenants:Console:Oidc:ClientSecret` | — | Client secret (optional for public clients, which rely on PKCE) |
| `Tenants:Console:Oidc:Scope` | `openid profile email` | Space-separated scopes requested |
| `Tenants:Console:Oidc:CallbackPath` | `/api/console/oidc/callback` | Redirect URI path registered at the provider, on the console's host (`https://admin.logs.example.com/api/console/oidc/callback`) |
| `Tenants:Console:Oidc:DisplayName` | `single sign-on` | Sign-in button text: "Sign in with …" |
| `Tenants:Console:Oidc:RequireHttpsMetadata` | `true` | `false` only for a provider on plain HTTP in local testing |
| `Tenants:Console:Oidc:GroupClaim` | `groups` | ID token claim holding the user's groups |
| `Tenants:Console:Oidc:SuperAdminGroups` | — | List of `GroupClaim` values that make someone a super-admin (`Tenants:Console:Oidc:SuperAdminGroups:0=telltail-super-admins`), checked at every sign-in. Required with `Authority`: the server doesn't start without one |
| `Tenants:Console:Saml:IdpMetadataUrl` | — | HTTPS URL of the identity provider's SAML metadata, for the super-admins' [SAML single sign-on](/operations/tenants#with-saml). Setting it (or `IdpSsoUrl`) turns it on; the console's own, apart from `Auth:Saml` |
| `Tenants:Console:Saml:IdpMetadataRefreshInterval` | `01:00:00` | How long fetched metadata is used before it is fetched again, as `Auth:Saml:IdpMetadataRefreshInterval` |
| `Tenants:Console:Saml:IdpEntityId` | — | The identity provider's entity ID; required without metadata, checked against it with |
| `Tenants:Console:Saml:IdpSsoUrl` | — | Without metadata: the identity provider's single sign-on URL (HTTP-Redirect binding) |
| `Tenants:Console:Saml:IdpCertificate` | — | The identity provider's signing certificate(s), PEM or base64 DER; required without metadata, trusted instead of the metadata's with it |
| `Tenants:Console:Saml:IdpCertificateFile` | — | File holding `IdpCertificate` instead |
| `Tenants:Console:Saml:BaseUrl` | — | The console's public URL as browsers reach it; unset, `https://admin.<BaseDomain>`. Its host must be the console's |
| `Tenants:Console:Saml:EntityId` | — | The console's entity ID at the identity provider; unset, `{BaseUrl}/api/console/saml/metadata`. Never a tenant's (its `Auth:Saml:EntityId`, or the default its `Auth:Saml:BaseUrl` gives) |
| `Tenants:Console:Saml:DisplayName` | `SAML single sign-on` | Sign-in button text: "Sign in with …" |
| `Tenants:Console:Saml:NameIdFormat` | `urn:oasis:names:tc:SAML:2.0:nameid-format:persistent` | NameID format asked for, and the only one accepted (empty: any but transient), as `Auth:Saml:NameIdFormat` |
| `Tenants:Console:Saml:AllowUnspecifiedNameIdFormat` | `false` | Also accept a NameID with no format, or the unspecified one, as `Auth:Saml:AllowUnspecifiedNameIdFormat` |
| `Tenants:Console:Saml:UserNameAttribute` | — | Attribute naming a new super-admin; unset, the `EmailAttribute`, else the NameID. Only a name: never matched to an account |
| `Tenants:Console:Saml:EmailAttribute` | `email` | Attribute giving a new super-admin's email, their name without `UserNameAttribute` |
| `Tenants:Console:Saml:GroupAttribute` | `groups` | Attribute holding the user's groups |
| `Tenants:Console:Saml:SuperAdminGroups` | — | List of `GroupAttribute` values that make someone a super-admin (`Tenants:Console:Saml:SuperAdminGroups:0=telltail-super-admins`), checked at every sign-in. Required: the server doesn't start without one |
| `Tenants:Console:Saml:ClockSkew` | `00:02:00` | Clock difference allowed with the identity provider (at most 10 minutes) |
| `Tenants:Console:Saml:AllowSha1` | `false` | Accept SHA-1 signatures, which can be forged with enough effort |
| `Tenants:Console:Saml:CertificateFile` | — | PFX file with the console's own certificate and RSA key: decrypts encrypted assertions, signs requests with `SignAuthnRequests`; published in its metadata |
| `Tenants:Console:Saml:CertificatePassword` | — | Password of `CertificateFile`; prefer an environment variable |
| `Tenants:Console:Saml:SignAuthnRequests` | `false` | Sign sign-in requests with `CertificateFile` |
| `Tenants:Console:RequireTwoFactor` | `false` | Super-admins with a password must sign in with [two factors](/operations/tenants#two-factor-sign-in): one without is asked to set it up at their next sign-in, and can do nothing else until then, nor can their access tokens; single sign-on's super-admins (OIDC or SAML) have no password, and are left to their identity provider |
| `Tenants:DatabaseUsers:Enabled` | `false` | In scaled mode, each tenant opens its PostgreSQL and ClickHouse databases as a [user of its own](/operations/tenants#database-users) that can use only them, and signs in to Redis as one that can use only its live tail channel (where Redis has ACLs: [found out](/operations/tenants#redis)). Needs the right to make users. The embedded store and SQLite ignore it |
| `Tenants:DatabaseUsers:Redis` | `true` | With `DatabaseUsers:Enabled`, also a [Redis user](/operations/tenants#redis) for each tenant. `false`: tenants sign in to Redis with the server's credentials, while their database users stay |
| `Tenants:DatabaseUsers:Secret` | — | What the tenants' database passwords are derived from (they aren't stored). Required while `DatabaseUsers:Enabled`, at least 32 characters, the same on every node. A new one gives every tenant new passwords: [stop all nodes first](/operations/tenants#database-users) |

`Tenants:Defaults` holds settings of this page for every tenant (`Tenants__Defaults__Query__Timeout=00:00:10`), and `Tenants:Settings` those of one, by its name (`Tenants__Settings__acme__Query__Timeout=00:01:00`). [What a tenant is configured with](/operations/tenants#settings) lists what it takes from the server without them, and what can't be set.

## Alerts

See [Dashboards and alerts](/features/dashboards-alerts).

| Key | Default | Meaning |
| --- | --- | --- |
| `Alerts:Enabled` | `true` | Run the alert scheduler. `false`: rules are kept but never evaluated |
| `Alerts:TickInterval` | `00:00:05` | How often the scheduler looks for rules that are due |
| `Alerts:MaxConcurrency` | `4` | Most rules evaluated at once |
| `Alerts:MaxGroupsPerRule` | `100` | Most groups a [grouped rule](/features/dashboards-alerts#grouped-rules) evaluates (taken as 1 to 1000); with more, only the ones furthest past the threshold are. A rule keeps at most twice this many groups between evaluations |
| `Alerts:Anomaly:Lookback` | `28.00:00:00` | How much history an [anomaly rule](/features/dashboards-alerts#anomaly-rules)'s baseline learns from (taken as 2 to 56 days; at most `Query:MaxRange`, and anomaly rules are refused when that is under 2 days) |
| `Alerts:Anomaly:RefreshInterval` | `01:00:00` | How often the leader learns each anomaly rule's baselines again (at least a minute); a rule whose query, window or signals change is learned again within a minute |
| `Alerts:Anomaly:MaxRows` | `50000` | Most history rows one refresh (or preview) of a rule reads per series, for up to `Alerts:MaxGroupsPerRule` series (at least 1000; the default covers 28 days of a 1m window); past that a series' oldest history is left out. A grouped rule's refresh may hold this many rows (8 bytes each) for each group it learns, up to `Alerts:Anomaly:MaxReadRows` |
| `Alerts:Anomaly:MaxReadRows` | `5000000` | Most history rows one refresh reads in all, whatever its groups (at least `Alerts:Anomaly:MaxRows`; the default covers 100 groups of a 1m window over 28 days); a preview reads a fifth of it. A read also keeps at most twice `Alerts:MaxGroupsPerRule` groups |
| `Alerts:Anomaly:RefreshTimeout` | `00:10:00` | Most time one rule's refresh takes (at least a second); past it the rule keeps the baselines it had and the error is shown on it. A refresh of 30 seconds or more is logged |
| `Alerts:PublicUrl` | — | The address users reach TellTail at (`https://logs.example.com`); notifications then link to the matching events |
| `Alerts:Webhook:Timeout` | `00:00:10` | Per attempt, for webhook, Slack, Teams, PagerDuty, Opsgenie, GitHub and Jira channels (they all follow the `Alerts:Webhook:*` settings) |
| `Alerts:Webhook:MaxAttempts` | `3` | Attempts per notification (network errors, timeouts, `5xx` and `429` are retried) |
| `Alerts:Webhook:RetryDelay` | `00:00:02` | Wait before the second attempt; doubles for each later one |
| `Alerts:Webhook:AllowLoopback` | `false` | Allow `127.0.0.0/8` and `::1` |
| `Alerts:Webhook:AllowPrivateNetworks` | `true` | Allow `10/8`, `172.16/12`, `192.168/16`, `100.64/10` and `fc00::/7` |
| `Alerts:Webhook:AllowedNetworks` | — | List of CIDRs always allowed, even in otherwise blocked ranges (link-local, reserved) |
| `Alerts:Webhook:DeniedNetworks` | — | List of CIDRs always blocked, unless also allowed |
| `Alerts:Email:Host` | — | SMTP server; email channels need it and `From` |
| `Alerts:Email:Port` | `0` | `0`: 25, or 465 with `SslOnConnect` |
| `Alerts:Email:Security` | `Auto` | `Auto` (TLS on 465, else STARTTLS if offered), `None`, `StartTls`, `StartTlsWhenAvailable` or `SslOnConnect` |
| `Alerts:Email:UserName` | — | Signs in when set (with `Security` `None` the password is sent unencrypted: a warning is logged at startup) |
| `Alerts:Email:Password` | — | Set it through the environment (`Alerts__Email__Password`) |
| `Alerts:Email:From` | — | Sender, e.g. `TellTail <alerts@example.com>` |
| `Alerts:Email:Timeout` | `00:00:30` | Per attempt |
| `Alerts:Email:MaxAttempts` | `3` | Attempts per notification (connection errors, timeouts and `4xx` replies are retried) |
| `Alerts:Email:RetryDelay` | `00:00:02` | Wait before the second attempt; doubles for each later one |

## HTTP checks

See [HTTP checks](/features/http-checks).

| Key | Default | Meaning |
| --- | --- | --- |
| `HttpChecks:Enabled` | `true` | Run checks on their schedule (on the leader). `false`: checks are kept and can be run by hand |
| `HttpChecks:MaxConcurrency` | `16` | Most checks running at once |
| `HttpChecks:RefreshInterval` | `00:00:10` | How often the scheduler reads the checks again (changes made on another node); at most `1.00:00:00` |
| `HttpChecks:AllowedMethods` | `GET, HEAD, OPTIONS` | Methods Editors may save and run checks with, comma-separated, among `GET`, `HEAD`, `POST`, `PUT`, `PATCH` and `OPTIONS`. Add `POST`, `PUT` or `PATCH` to let Editors send a body; a saved check whose method is no longer listed is `blocked` |
| `HttpChecks:AllowLoopback` | `false` | Allow `127.0.0.0/8` and `::1` |
| `HttpChecks:AllowPrivateNetworks` | `true` | Allow `10/8`, `172.16/12`, `192.168/16`, `100.64/10` and `fc00::/7` |
| `HttpChecks:AllowedNetworks` | — | List of CIDRs always allowed, even in otherwise blocked ranges (link-local, reserved) |
| `HttpChecks:DeniedNetworks` | — | List of CIDRs always blocked, unless also allowed |

## Scheduled reports

See [Scheduled reports](/features/reports). Reports are emailed through the alert email settings (`Alerts:Email:*`); their links use `Alerts:PublicUrl`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Reports:Enabled` | `true` | Run reports on their schedules (on the leader). `false`: reports are kept and can be sent by hand |
| `Reports:TickInterval` | `00:00:15` | How often the leader looks for reports that are due (so a run starts up to this late) |
| `Reports:MaxConcurrency` | `2` | Most reports running at once; when more are due, the one due longest goes first and the others wait |
| `Reports:RunTimeout` | `00:05:00` | Longest one run may take (queries, drawing and sending); it fails past this |
| `Reports:MissedRunWindow` | `12:00:00` | A run missed while no node ran reports (the server was down) still goes if it is at most this late (give or take two ticks: `0` is only on time); an older one is skipped. Only the latest missed run ever goes |
| `Reports:MaxAttachmentBytes` | `10485760` | Largest attachment (at least 65536): a PDF or PNG past it fails, a CSV is cut to the rows that fit |
| `Reports:MaxRows` | `10000` | Most rows a CSV holds (also at most `Query:MaxRows`) |
| `Reports:MaxReports` | `200` | Most reports a server has |
| `Reports:PanelConcurrency` | `4` | Panel queries of one dashboard report running at once |

## Rollups

See [Rollups](/features/rollups).

| Key | Default | Meaning |
| --- | --- | --- |
| `Rollups:Enabled` | `true` | Build rollups (on the leader). `false`: queries still read what was built, up to where it was built (without events that arrive late meanwhile); every node notes late events either way, so they're built in once it's back on |
| `Rollups:Interval` | `00:01:00` | How often the leader builds the buckets that closed since its last pass; from 1 second to 1 day |
| `Rollups:Lag` | `00:05:00` | How long after a bucket ends it is built. Events committed more than half of this after their timestamp are late: their hours are built again. From 1 minute to 1 day; set the same on every node |

## Assistant

See [Assistant](/features/assistant). The endpoint itself is set in **Settings › Assistant**; these limit what it may cost and reach. The server makes the requests, so they follow the same address rules as alert webhooks, checked on every connection.

| Key | Default | Meaning |
| --- | --- | --- |
| `Assistant:Timeout` | `00:01:00` | How long a user's request to the assistant may take: one deadline for every call it makes to the endpoint (a question asked again after a query that doesn't parse, a retry after a `503` or `529` or for `max_completion_tokens`), the answers included |
| `Assistant:MaxOutputTokens` | `8192` | Most tokens the model may write per answer (its reasoning included, for models that reason first); 1 to 64000. Lower it if the endpoint refuses it as more than the model can write |
| `Assistant:RequestsPerHour` | `60` | Requests each user may make per hour (questions and explanations together); `0` turns the limit off. Counted per node |
| `Assistant:MaxExplainCharacters` | `30000` | Most characters of an event or trace sent to be explained, after redaction; at least 1000 |
| `Assistant:MaxPropertyNames` | `200` | Most property names sent with a question (`0`: none) |
| `Assistant:AllowLoopback` | `false` | Allow `127.0.0.0/8` and `::1` (a model server on the same host) |
| `Assistant:AllowPrivateNetworks` | `true` | Allow `10/8`, `172.16/12`, `192.168/16`, `100.64/10` and `fc00::/7` |
| `Assistant:AllowedNetworks` | — | List of CIDRs always allowed, even in otherwise blocked ranges (link-local, reserved) |
| `Assistant:DeniedNetworks` | — | List of CIDRs always blocked, unless also allowed |

## Templates

[Config as code](/features/templates#startup-apply): apply a directory of templates when the server starts.

| Key | Default | Meaning |
| --- | --- | --- |
| `Templates:Directory` | — | The directory of template files (`*.json`, any depth: the layout `telltail templates export --dir` writes, bundles, or both), relative to the content root |
| `Templates:ApplyOnStartup` | `false` | Import `Templates:Directory` as the server starts, before it takes requests, as the system (audit actor `templates`). Every node does; imports run one at a time and change nothing the second time. Unless `Templates:CreateOnly`, the rollups the directory declares are [managed](/features/templates#rollups-managed-by-the-startup-apply): those it no longer declares are deleted |
| `Templates:CreateOnly` | `false` | Only create what is missing: objects that exist (by name) are left as they are, so changes made in the UI stay; no rollup is marked as managed or deleted |
| `Templates:Strict` | `false` | A startup apply that fails (a file that isn't valid templates, an invalid object) stops the server. Off: it is logged (and audited) and the server starts without it |

## Backup

Scheduled, encrypted [metadata backups](/operations/backup). Read at startup.

| Key | Default | Meaning |
| --- | --- | --- |
| `Backup:Enabled` | `false` | Write a backup every `Interval` (on the leader). Needs `Passphrase` or `PassphraseFile` |
| `Backup:Directory` | `backups` | Folder for scheduled backups, relative to `Storage:DataPath` (or absolute) |
| `Backup:Interval` | `1.00:00:00` | Time between backups, from `00:01:00` to `30.00:00:00`; the first is due an interval after the newest in the folder |
| `Backup:Retain` | `7` | Backups kept, newest first; older ones are deleted after each backup |
| `Backup:MaxAge` | `00:00:00` | Also delete backups older than this (never the one just written); `00:00:00` keeps them by count only |
| `Backup:Passphrase` | — | Passphrase backups are encrypted with, at least 12 characters. Never logged |
| `Backup:PassphraseFile` | — | A file whose first line is the passphrase (relative to the content root), read before each backup; used instead of `Passphrase` |

## Snapshots

[Event data snapshots](/operations/snapshots) of the embedded store. Read at startup.

| Key | Default | Meaning |
| --- | --- | --- |
| `Snapshots:Enabled` | `false` | Take a snapshot every `Interval`. Embedded store only: the server refuses to start with it on ClickHouse, or without a `Destination` |
| `Snapshots:Destination` | — | Where snapshots go; none are taken until it is set. An absolute folder path (best on another volume), neither inside the data folder nor holding it, or `s3://bucket/prefix`, reached with the `Storage:Archive` connection settings (`ServiceUrl`, `Region`, `ForcePathStyle`, `AccessKeyId`, `SecretAccessKey`). In the tiered storage bucket, its prefix and `Storage:Archive:Prefix` must not overlap. The first snapshot claims it for this server's store (object storage must support conditional writes, `If-None-Match`); another store's snapshots there are refused until it is taken over (`snapshot take-over`, refused while the owner's server holds a fresh lease there unless `--force`) |
| `Snapshots:Interval` | `1.00:00:00` | Time between snapshots, from `00:01:00` to `30.00:00:00`; the first is due an interval after the newest scheduled snapshot in the destination |
| `Snapshots:Retain` | `7` | Scheduled snapshots kept, newest first, after each snapshot, and apart from them as many taken on request; files no snapshot in the destination needs are deleted |
| `Snapshots:VerifyPercent` | `10` | Share (0 to 100) of the reused files each snapshot downloads and checks against their SHA-256, rounded up, those checked longest ago first (each at least every `100 / VerifyPercent` snapshots); a damaged file is copied again |
| `Snapshots:MaxAge` | `00:00:00` | Also delete snapshots older than this (never the one just taken); `00:00:00` keeps them by count only |

## Plugins

[Plugins](/features/plugins): programs installed in a folder on each node, run as separate processes. Instances are set up under **Settings › Plugins**.

| Key | Default | Meaning |
| --- | --- | --- |
| `Plugins:Enabled` | `true` | This node runs plugin instances. `false` keeps the instances but starts no process here: their outputs and channels fail and retry |
| `Plugins:Path` | — | The folder plugins are installed in, one sub-folder each (relative to the content root). Empty: `plugins` in `Storage:DataPath` |
| `Plugins:RefreshInterval` | `00:00:10` | How often plugins are discovered again and instances read again (changes made on another node) |
| `Plugins:StartTimeout` | `00:00:10` | How long a starting plugin may take to answer `initialize` |
| `Plugins:RequestTimeout` | `00:00:30` | How long a plugin may take to take and answer an `events` or `notify` request, from when the server starts writing it (waiting for earlier writes to it is limited by this too, separately); then the delivery fails and is retried. A plugin that hasn't read a request by then (or any answer the server writes to it) is killed and restarted |
| `Plugins:StopTimeout` | `00:00:05` | How long a stopping plugin may take to exit after `shutdown` before it and the processes it started are killed |
| `Plugins:RestartDelay` | `00:00:01` | Wait before restarting a plugin that exited or failed to start; doubles with each crash in a row |
| `Plugins:MaxRestartDelay` | `00:05:00` | Longest wait before a restart (at least `RestartDelay`) |
| `Plugins:MaxCrashes` | `5` | Crashes within `CrashWindow` after which an instance is `failed` and not restarted until it is changed or restarted |
| `Plugins:CrashWindow` | `00:10:00` | See `MaxCrashes` |
| `Plugins:MaxLineBytes` | `1048576` | Longest line read from a plugin (64 KiB to 64 MiB), sent to it in `initialize`; longer lines are skipped and logged, and a request that long is answered with an error (`tooLarge`). The SDK keeps an input's messages within it. An input instance can hold about 9 lines of this size at once (4 requests being stored, 4 waiting, and the line being read) |
| `Plugins:MaxBatchEvents` | `1000` | Most events an input sends in one `events` message |
| `Plugins:MaxLogLinesPerMinute` | `600` | Most lines (standard error and `log` messages) logged per instance per minute; the rest are counted |

## Hosting settings

Standard ASP.NET Core settings that matter for TellTail:

| Setting | Meaning |
| --- | --- |
| `ASPNETCORE_HTTP_PORTS` | HTTP ports (the Docker image uses `80`; services use `5341`) |
| `ASPNETCORE_HTTPS_PORTS` | HTTPS ports, with `Kestrel__Certificates__Default__Path` (+ `__Password`, or `__KeyPath` for PEM) |
| `ASPNETCORE_URLS`, `--urls` | Listen URLs, instead of the two above |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | `true` behind a TLS-terminating proxy: trust `X-Forwarded-Proto` / `X-Forwarded-For` |
| `Logging__LogLevel__Default` | Server log level (`Information`) |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Export the server's own traces, metrics and logs over OTLP |
