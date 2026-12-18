# Retention

Admins set how long data is kept under **Settings › Retention**:

| Setting | Default |
| --- | --- |
| Events | Forever |
| Spans | Forever |
| Metrics | Forever |
| Profiles | Forever |
| Audit log | 365 days |

Each is a number of days, or empty for forever. The policy is stored in the metadata database, so it survives restarts and applies to every node.

## Rules by level or filter

On embedded storage you can also keep some events for a different time than the rest, for example errors for 90 days and debug events for 3. Each rule is a [TQL](/query/) filter plus a number of days (up to 20 rules):

| Filter | Days |
| --- | --- |
| `@Level = 'Error'` | 90 |
| `@Level = 'Debug'` | 3 |

The first rule an event matches decides how long it is kept; events matching no rule use the **Events** setting. Rules apply to events only, not spans, metrics or profiles. On ClickHouse the rules editor is hidden and only the Events, Spans, Metrics and Profiles settings apply.

## When data is deleted

A retention pass runs at startup and then every `Storage:Retention:Interval` (default 1 hour). **Run now** on Settings › Retention (or `POST /api/retention/run`) runs one immediately. The last run's time and what it deleted (events, spans, metric data points and profile samples counted apart) show on **Settings › Storage**, next to [storage usage](/operations/storage-usage). While a [cutover to ClickHouse](/operations/migration) runs, embedded retention skips its passes (the last run says so); the next pass after it catches up.

Deletion is coarse, so data can outlive its cutoff for a while:

- **Embedded storage** keeps recent data in a hot table and periodically seals it into compressed Parquet segment files (`Storage:Seal:Interval`, default 15 minutes, or `Storage:Seal:MaxRows`, default 1,000,000 rows; profile samples also once their stacks add up to `Storage:Seal:MaxProfileStackBytes`, default 1 GiB; a seal sorts the whole hot table, so sealing that much can take a few GB of memory: lower it on hosts with little RAM, a value of 0 or less counting as 1, a seal at every check). Retention deletes whole segments whose newest event (span, data point, profile) is older than the cutoff, with the files beside them (token filters, a profile segment's frames file); rows still in the hot table wait for the next seal. Files are removed once no running query can still be reading them.
  With rules set, a pass also rewrites segments that hold expired events, without them.
  Segments moved to object storage ([tiered storage](/operations/tiered-storage)) are deleted there too.
- **ClickHouse** tables are partitioned by day. Each pass sets the tables' TTL from the policy and drops whole daily partitions past the cutoff. Changing a TTL briefly stops ClickHouse's TTL merges; every pass restarts them, in case a crash left them stopped, once the table's TTL is the policy's and no TTL change (its `MATERIALIZE TTL` mutation) is pending. A TTL change that keeps failing therefore leaves them stopped (expired rows then go with their daily partition): check `system.mutations` for its `latest_fail_reason`. In scaled mode passes run one at a time across nodes, a manual run included.
  A ClickHouse TTL can't reach past 2106-02-07 06:28:15 UTC, so rows timestamped after that date, or whose retention reaches past it, expire on that date (earlier than the policy says).

[Pinned events](/features/pinned-events) are copies kept in the metadata database, so retention never deletes them.

[Rollups](/features/rollups) keep their buckets for their own retention, independently of the events': a query a rollup answers still counts events retention has since deleted, as they were when it was built.

## Compaction

Embedded storage seals small segments often. In the background, the segments of each finished UTC hour are merged into one, then those of each finished UTC day (`Storage:Compaction:*`, on by default, every 10 minutes), up to `Storage:Compaction:MaxRows` rows a segment (10 million) and, for profile samples, `Storage:Compaction:MaxProfileStackBytes` of stacks (1 GiB, as a merge sorts its rows like a seal does), or none at 0 or less; a segment already holding half of either is left as it is. Merging also drops events the policy has already expired. Each merge swaps the files in one catalog step, so searches and paging stay correct while it runs. Each pass also rewrites up to 4 local profile segments written before [frame ids](/features/profiles#how-samples-are-stored) that it doesn't merge, newest first, one at a time, until none is left, under the same limit on stack bytes (none at 0 or less); a pass that rewrites or fails to rewrite one logs how many are still to do and how many are left as they are, over the limit (also logged when that count changes). Compaction pauses while a [migration](/operations/migration) to ClickHouse is copying segments, and the profile rewrites stop before the next segment once one starts. Segments moved to [object storage](/operations/tiered-storage) aren't compacted.

## API

```http
GET  /api/retention        → { "eventsDays": 30, "spansDays": 7, "metricsDays": 30, "profilesDays": 7, "auditDays": 365, "lastRun": {...} }
PUT  /api/retention        { "eventsDays": 30, "spansDays": 7, "metricsDays": 30, "profilesDays": 7, "auditDays": 365,
                             "eventRules": [{ "filter": "@Level = 'Debug'", "days": 3 }] }
POST /api/retention/run
```

Admin only; changes and manual runs are recorded in the audit log. A `PUT` replaces every limit: one it omits is kept forever (event rules it omits are kept as they are).
