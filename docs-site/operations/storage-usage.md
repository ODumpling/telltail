# Storage usage

**Settings › Storage** shows how much the store holds: events, spans, metric data points and profile samples, the hot table, segment files (each kind with the files beside its segments, counted apart: token filters, span segments' trace id filters and profile segments' frames files) and the last [retention](/operations/retention) run. On embedded storage it also warns of profile segments missing their [frames file](/features/profiles#how-samples-are-stored) (deleted by hand), whose frames read as unknown until it is restored, and lists those files' paths in the data folder, to restore from a backup, and counts the profile segments written in [smaller row groups](#profile-segments-in-smaller-row-groups) for deep stacks. Admins also get **What fills the store**, a breakdown of the events of a time range (the last hour to the last 30 days; 24 hours by default):

- **Events over time:** events per time bucket over the range. Buckets follow each event's own timestamp, not when it was ingested, so events sent late land where their timestamp puts them. The bucket width is picked for the range (at most 120 buckets: 1 minute for an hour, 15 minutes for a day, 12 hours for 30 days and so on).
- **Breakdown** by **service**, **level**, **event type** or **signal**: the range's events and total estimated size, then each group's events, estimated bytes and share of the range. The 10 largest groups are listed, the rest added up as **Other**. Sort by size or by event count.
- **Noisiest event types:** the 10 event types with the most events, each with a link to the Events page filtered on that type (`@EventType = …`) over the same range.

The breakdown counts events only, not spans, metrics or profiles, and works on both embedded storage and ClickHouse.

On embedded storage, **On disk** also counts the files of [rollup buckets sealed out of the hot database](/features/rollups#in-the-embedded-store). The hot database file keeps its size when rows are sealed or deleted: the room they took is used for new rows before the file grows again.

## How bytes are estimated

Compressed files can't be split by service or level, so the breakdown estimates each event's size the same way on every store: its text **uncompressed**, as UTF-8 bytes, plus 36 bytes for its fixed-size fields:

- level, message template, message, exception, service, environment, trace id, span id, error group and [pattern](/features/log-patterns);
- the properties, as the JSON text the store keeps;
- the keys and values of its resource attributes;
- 36 bytes for its id (16), timestamp and ingest time (8 each) and event type (4).

On disk, embedded storage (compressed Parquet segments, after a while in the hot table) and ClickHouse (compressed columns) take several times less, and repeated values compress best. So read the estimate as each group's **share** of what is stored, not as the size of its files; the totals at the top of the page are the real disk use. Properties count as their JSON text, which each store writes a little differently (ClickHouse, for example, rewrites numbers it can't parse), so the same events can be estimated a few bytes apart on the two stores.

## Signals overlap

An event can match several [signals](/features/live-tail-signals), and many events match none, so the signal breakdown lists each signal on its own: the events matching its filter and their size. Added up, signals can come to more than the whole range, or less. At most 50 signals are counted (in title order), and only while their filters add up to 32,000 characters or less, to 10,000 terms or less and to 512 KB of values or less as sent to the store (the [size limits](/features/live-tail-signals#size-limit) of signals selected together); a signal whose filter no longer parses is skipped too, and the page says how many were. Without signals to count, nothing is read.

## Cost

Each view is one scan of the range: the events in it are read, sizes included, so a breakdown over 30 days of a busy store reads 30 days of data. Events over time counts events only (`bytes=false`), which reads only their timestamps, not their text. The page keeps each result for 5 minutes; **Refresh** reads the range again, keeping the last result on screen meanwhile. It runs under the same `Query:*` limits as searches: `Query:Timeout` stops it, and `Query:MaxRange` caps the range (a request without `from` covers 24 hours, or `Query:MaxRange` when shorter). Pick a shorter range if it times out.

A breakdown adds up the range's events per group (service, level, event type or time bucket), then keeps the largest groups and the totals over all of them. Both come from the same read, so the groups shown and **Other** always add up to the total. On ClickHouse, the sums per group spill to disk past 512 MiB. Event types are the groups that grow with the data (one per distinct message template), so ClickHouse ranks them without holding them in memory a second time; earlier versions did, to total them, whether the sums spilled or not. Their labels are read afterwards, for the types shown only. Peak memory of a breakdown by event type with a 32 MiB limit, on a server with 4 cores, two runs each:

| Event types | 25.8 | 25.8, earlier versions | 26.11 | 26.11, earlier versions |
| --- | --- | --- | --- | --- |
| 2 million | 83–98 MiB | 108 MiB | 54–56 MiB | 89 MiB |
| 4 million | 92–124 MiB | 210–211 MiB | 57 MiB | 178–179 MiB |
| 8 million | 199–201 MiB | 414–417 MiB | 56–61 MiB | 348–349 MiB |

Up to about two million types the two cost about the same, and which is lower depends on when the sums spill (one run on 25.8 measured 123 MiB, against 110 MiB for the earlier query). Past that, earlier versions grow with the types, and this version stays flat on 26.11. On 25.8 it usually takes less, often about half, but not always: merging the spilled sums back grows with the types and with the server's cores, and depends on when they spill. Over 36 more runs at four million types it took 90–259 MiB, 0.43 to 1.25 times the earlier query, and more than 0.9 times in 10 of them. On 16 cores, four million types took 282–285 MiB against 361–362 MiB for the earlier query (26.11: 79–80 MiB against 184–188 MiB). Services, levels and time buckets are few, and are totalled as before.

## Profile segments in smaller row groups

On embedded storage, a profile segment holding deep stacks is written in row groups of fewer rows than DuckDB's default (122,880), sized so that each holds about 16 MB of frame ids at most, which a reader decompresses at once (see [how samples are stored](/features/profiles#how-samples-are-stored)). A row group holds 2,048 rows at least, so one of stacks over about 950 frames deep (with more distinct frames than a dictionary takes) holds more. The size is chosen for the whole file from its densest part, so when a few deep stacks (one service's, say) share a segment with many shallow ones, the shallow rows are cut small too, and the segment takes more bytes than it would in default row groups: in one measured mix, almost three times as many. A segment of deep stacks alone is hardly larger for it.

The **Profile segments** card counts every segment written in smaller row groups, mixed or not, when there are any: how many, their bytes and their share of the profile segments' bytes (frames files aside, rounded down to a tenth of a percent). Since segments of deep stacks alone count too, once the share is complete (below) it is an upper bound on the bytes the cut costs. Each seal that writes such a segment logs it at Information level, with its samples, row group size and bytes:

```text
Sealed 5000 profiles into segments/profiles/2026/12/24/seg-….parquet (1234567 bytes) in row groups of 2048 rows, cut below the default for deep stacks
```

A merge of profile segments sizes its output the same way, and it is counted the same way. Segments written by earlier versions aren't counted, whatever their row groups: compaction merges only small segments, so most are never written again and stay uncounted until retention deletes them. Until they are gone the share is incomplete and can understate the cost: it is complete once the profile retention period has passed since the upgrade, and with profiles kept forever (the default) never. Meanwhile, compare the cut segments' bytes with those of the profile segments sealed since the upgrade (each segment's `sealedAt` in `GET /api/admin/storage`).

If on a real deployment the cut segments come to 20% or more of the profile segments' bytes, and profile segments to 10% or more of the store (or 1 GiB or more), please comment on [issue #312](https://github.com/ODumpling/telltail/issues/312) with those figures: writing deep stacks into segments of their own would then be worth it. While the cut segments come to under 20% of the profile segments' bytes, it would save less than about 13% of them; under 10% of the store and 1 GiB, the profile segments are too small a part of it to matter.

## API

```http
GET /api/admin/storage/usage?by=service&from=2026-12-03T00:00:00Z&to=2026-12-04T00:00:00Z&top=10&sort=bytes
```

```json
{
  "by": "service",
  "from": "2026-12-03T00:00:00+00:00",
  "to": "2026-12-04T00:00:00+00:00",
  "total": { "events": 120000, "bytes": 52000000 },
  "groups": [
    { "key": "checkout", "label": null, "events": 80000, "bytes": 40000000 },
    { "key": null, "label": null, "events": 1000, "bytes": 300000 }
  ],
  "other": { "groups": 3, "events": 39000, "bytes": 11700000 },
  "bucketMs": null,
  "skipped": 0
}
```

| Parameter | Default | |
| --- | --- | --- |
| `by` | | `service`, `level`, `eventType`, `signal` or `time` |
| `from`, `to` | the last 24 hours | `from` inclusive, `to` exclusive |
| `top` | 10 | 1 to 100 largest groups (service, level, event type) |
| `sort` | `bytes` | `bytes` or `events`: what ranks the groups (and signals) |
| `bytes` | `true` | `false`: count events only, a lighter scan: every `bytes` is 0 and groups rank by events (`sort=bytes` is refused) |

`key` is the service or level (null for events without a service), the event type (a number), the bucket start (`by=time`, oldest first, with `bucketMs` its width; buckets without events are left out) or the signal id. `label` is a message template of the event type, or the signal's title. `other` sums the groups past `top` (null when none are); signals have no `other`, and `skipped` says how many weren't counted (with none counted, `total` is 0: nothing is read). `by` comes back as written in the table above, whatever the request's case. Admin only.
