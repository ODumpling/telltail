# Tiered storage

Keeping months of logs on the server's own disk gets expensive. With tiered storage, the embedded store moves sealed Parquet segments older than a few days to a bucket of an S3-compatible object store (AWS S3, MinIO, Ceph, Cloudflare R2, Backblaze B2 and the like) and reads them from there when a query needs them. Recent data stays on local disk, where it is fastest; old data costs what object storage costs.

This is for the **embedded store** (single node, `Storage:Provider=Embedded`). On ClickHouse, use ClickHouse's own tiered storage instead: a storage policy with an S3 disk and a `TTL ... TO VOLUME` move. The server refuses to start with `Storage:Archive:Enabled=true` on ClickHouse, whether `Storage:Provider` says ClickHouse or a [migration's cutover](/operations/migration) switched the server to it with `Storage:Provider` unset.

## Turning it on

```json
{
  "Storage": {
    "Archive": {
      "Enabled": true,
      "After": "7.00:00:00",
      "Bucket": "telltail-archive",
      "Prefix": "prod/"
    }
  }
}
```

For a service other than AWS, add `ServiceUrl` (and usually `ForcePathStyle: true`):

```bash
Storage__Archive__Enabled=true
Storage__Archive__Bucket=telltail-archive
Storage__Archive__ServiceUrl=https://minio.storage.internal:9000
Storage__Archive__ForcePathStyle=true
Storage__Archive__AccessKeyId=...
Storage__Archive__SecretAccessKey=...
```

Credentials don't go in `ServiceUrl` (`https://key:secret@host`): the server refuses to start with a user name or password there, since the URL can end up in logs. Without `AccessKeyId` and `SecretAccessKey`, the usual sources are used: environment variables (`AWS_ACCESS_KEY_ID`, ...), the shared profile, or the instance or pod role (IAM roles for service accounts, EC2 instance profiles). The credentials need `s3:PutObject`, `s3:GetObject` and `s3:DeleteObject` on the prefix (plus `s3:GetObject` for the size check, which is a `HEAD` request). Give TellTail a bucket, or a prefix, of its own: it never lists the bucket, but it deletes the objects it wrote.

All settings are in the [configuration reference](/reference/configuration#storage). On Kubernetes, the Helm chart's `archive` values set them (single mode only), with the credentials from a Secret (`archive.existingSecret`, keys `access-key-id` and `secret-access-key`).

The archive's endpoint and credentials are configuration only: no API or page changes them, so only whoever configures the server decides where segment data goes and which network address the server connects to. The secret key is never logged.

## What moves, and when

A segment is archived once its **newest** row is older than `Storage:Archive:After` (7 days by default). Event, span, metric and profile segments all move the same way; what is still in the hot table (not sealed yet) never does. The archive job runs at startup and then every `Storage:Archive:Interval` (10 minutes), on the leader node only, one segment at a time:

1. it records that an upload is under way (so an interrupted pass is cleaned up),
2. uploads the segment (the upload carries its MD5 checksum, so the service refuses a body damaged on the way) and checks the object's size against the catalog's,
3. switches the segment's catalog entry to the object, in one transaction, recording its MD5 (unless a migration to ClickHouse started or retention was paused during the upload: then the segment stays local and the next pass deletes the upload),
4. deletes the local file once no query that started before the switch still reads it.

An upload that fails in a way that may pass (a `5xx`, `408`, `429` or `499` answer, a dropped connection), or that sends nothing for `Storage:Archive:StallTimeout` (5 minutes), is sent again, up to 3 times in all (each part of a segment over 1 GB on its own), each retry logged as a warning naming the key, the reason and the attempt; a slow upload that keeps sending is never cut off, however long the segment takes. An attempt given up can still complete at the service later: it carries the same bytes, checked against the same MD5, so the object is the same. Once the attempts are spent the pass fails, the segment stays local, and the next pass tries again.

Whatever happens in between (a crash, a restart, the network failing), each segment is either local or archived, never neither or both: a pass stopped before step 3 leaves the segment local, and the next pass deletes the partial upload first; one stopped after it leaves a local file that the next startup deletes. Nothing is lost or read twice.

The segment's **catalog entry stays local**: its time range, row count, services, and its sidecar files (the [token filter](/reference/configuration#storage) text searches use; for span segments, a filter of their trace ids written when they are archived; for event segments, the range of their event ids). Those let queries skip archived segments without downloading them. A profile segment's frames file (the names of its stacks' [frame ids](/features/profiles#how-samples-are-stored)) stays local too, and is never uploaded: the local disk, and backups of the data folder, hold the only copy of those names, so an archived profile segment can't be read without it.

A segment is archived as it is: compaction has normally merged it into one segment per day long before, and compaction leaves archived segments alone. So does its rewrite of profile segments written before [frame ids](/features/profiles#how-samples-are-stored): one archived before it got to it is read with its names in its stacks, as before, until retention deletes it, rather than downloaded and uploaded again. Passes are skipped while a [migration to ClickHouse](/operations/migration) copies segments, and while retention is paused for a cutover.

## Queries over archived data

Searches, aggregates, error groups, traces, metrics and profiles read archived segments transparently: a query that needs one downloads it into a local cache (`<data>/archive-cache`) and reads it from there with DuckDB, as it would a local segment. Downloading whole segments, rather than reading them over the network, keeps queries working the same whether the store is fast or slow, and keeps DuckDB's reads local.

- **Only what a query needs is downloaded.** Segments outside its time range aren't; nor are segments the text filter rules out (`'timeout'`, `@Message ci_contains ...`, `@Message search ...`), event lookups by id (opening an event) other than the one holding it, or trace lookups other than those holding the trace. A search newest-first stops downloading once its page is full, as it stops reading local segments.
- **The cache** holds at most `Storage:Archive:CacheBytes` (10 GiB by default); once over, the least recently used segments are deleted. Segments a running query reads stay until it ends, so one query over more archived data than the cache holds still runs, and the cache is back within its size afterwards. Concurrent queries needing the same segment share one download. The cache is emptied at startup.
- **Limits and cancellation apply.** Downloads count toward the query's time (`Query:Timeout`), and a cancelled or timed-out query stops its downloads (one another query also waits for carries on).
- **The first query over an archived range is slower** (each segment is downloaded once). Narrow the time range or add a text filter on old data. Size the cache to the archived range people query most.
- **One query reads at most `Storage:Archive:MaxQueryBytes`** of archived segments (by default `CacheBytes`, but at least 10 GiB, so a small or zero cache doesn't refuse every query), whether it downloads them or finds them in the cache. A query that would need more is refused with a `400` (`range_too_large`) the pages show as "The query needs 14.2 GiB of segments archived in object storage, more than one query may read (10 GiB, Storage:Archive:MaxQueryBytes). Pick a shorter time range." The pages that read their whole time range list the archived segments they need first, so they are refused before downloading anything; they reach the limit when their range reaches far into archived data: **Errors** (error groups), the **service map**, **service performance** (services, operations, latency), **What fills the store** under **Settings › Storage**, **metrics** charts, **profiles**, aggregate queries (`select ... group by`) and dashboards built on them. Searches read segments in growing batches, newest first, and stop at a full page, so they rarely reach the limit; one that does (a filter that matches little, over a long range) is refused at the batch that would take it past, after reading (and downloading, unless cached) the batches before it, which stay in the cache for the next query. Pick a shorter range, or raise the limit (the disk it can take is below).
- **Disk:** the cache holds up to `CacheBytes`, and each running query can pin up to `MaxQueryBytes` past it until it ends, so leave room for `CacheBytes` plus `MaxQueryBytes` for each query over archived data you expect at once.

A download that fails, whose size doesn't match the catalog's, or whose MD5 doesn't match the one recorded when it was uploaded, fails the query (a later query tries again) and is never read: a damaged object fails with an error naming its key (restore it from a bucket version or replica). A damaged object isn't downloaded again for a minute: queries needing it meanwhile fail at once with the same error, so a restored object is read a minute after the failure at most. Segments archived before MD5s were recorded are checked by size only.

### Callers under access policies

`MaxQueryBytes` limits only callers no [access policy](/operations/access-policies) applies to. A query lists the archived segments in its range (and those its text filter doesn't rule out) before the caller's policies narrow the rows, so a refusal, and the size it names, would tell a restricted caller how much archived data there is that they can't read. So a restricted caller's query (and an alert rule or scheduled report read as one) is never refused for the archived data it needs, and what it reads of the archive doesn't depend on what is archived:

- **By default (`Storage:Archive:RestrictedReads: false`) it reads no archived segment**, as if they weren't stored: its results, counts and charts leave out data older than about `Storage:Archive:After` (what has been archived), with no error. Hot and local segments are read as usual, and so are [rollups](/features/rollups), whose buckets may have been built from data since archived (counted through the caller's policies, as for any rollup). Opening an archived event or trace by id finds nothing, and an error group's status can be changed only from its local occurrences.
- **With `Storage:Archive:RestrictedReads: true` it reads them, with no limit in bytes:** only `Query:Timeout` (or `Query:AlertTimeout`) bounds it, and `Query:MaxRange` where the read takes a range (not lookups by id, autocomplete samples or the spans a trace search reads outside its range). Such a query can download more than `MaxQueryBytes` and pin it in the cache until it ends, so set a `Query:Timeout` (and perhaps a `Query:MaxRange`) that keeps its downloads within the disk you have. How long a query takes, and so whether it times out, still depends on how much it downloads, as a query over local data depends on how much it scans. A damaged or unreachable archived object fails such a query as it would any other (naming the object, not its size), whatever rows it holds.

Callers no policy applies to (Admins and users outside every policy, unrestricted API keys) read the archive as above either way.

## Retention

[Retention](/operations/retention) applies to archived segments as to local ones. A segment past its retention is removed from the catalog first; its object is deleted by the next archive pass, once no query still reads it. Per-filter rules rewrite an archived segment holding events they expired: it is downloaded, written again without those events as a new local segment (archived again later), and its old object deleted. Each archived segment remembers when the rules last found nothing to remove in it, so a pass downloads only segments where rows have aged past a rule since; adding or changing a rule makes the next pass check every archived event segment once. An event segment holding events a rule has already expired is archived only after retention has rewritten it.

That check downloads archived segments in batches that fit in `Storage:Archive:CacheBytes` (a segment bigger than that alone), each released before the next is downloaded and recorded as checked as it goes, so a stopped pass picks up where it left off. So a rules change needs about `CacheBytes` of free disk for downloads (more only for a segment bigger than it), plus room for the local segments rewritten without the expired events, whatever the archive holds. Between batches the pass lets other jobs run: archiving, compaction, and the pause a [migration](/operations/migration) asks for (when it starts and for its cutover), which stops the pass after its current batch; the last run then shows what it removed and that it stopped part-way (`paused: true` in the API, with the counts), and the next pass picks up the rest. `MaxQueryBytes` doesn't apply to retention.

A pass applies the rules as they were when it started, through all its batches, however long that takes: rules saved meanwhile (including a rule removed to keep events) apply from the next pass. To be sure a pass doesn't remove what a rule you're removing matches, wait until **Settings › Storage** shows the running pass finished before relying on the change.

Deletes need the bucket: keep `Storage:Archive:Bucket` (and the credentials) set while any segment is archived, even with `Enabled=false`. With it set but `Enabled=false`, nothing new is archived, archived segments stay readable, and retention still deletes their objects. Without it, the server logs a warning at startup, and queries over archived segments fail.

## Monitoring

`GET /api/admin/storage` lists each segment with its `archiveKey` (`null` while it is local). The meter `TellTail.Storage` reports:

| Metric | |
|---|---|
| `telltail.storage.archive.segments`, `telltail.storage.archive.bytes` | Archived segments in the catalog now, and their bytes (not those retention has removed, whose objects are deleted once no query reads them) |
| `telltail.storage.archive.segments.archived`, `telltail.storage.archive.bytes.archived` | Segments (bytes) moved to object storage |
| `telltail.storage.archive.objects.deleted` | Archived objects deleted (retention, rewrites, interrupted uploads) |
| `telltail.storage.archive.failures` | Archive passes that failed; the job logs why and tries again a minute later |
| `telltail.storage.archive.cache.bytes` | Bytes in the cache now |
| `telltail.storage.archive.cache.hits`, `telltail.storage.archive.cache.misses` | Archived segments a query found in the cache, or had to download |
| `telltail.storage.archive.cache.evictions`, `telltail.storage.archive.cache.downloaded` | Segments dropped from the cache; bytes downloaded |
| `telltail.storage.archive.cache.failures` | Downloads that failed |

## Limits

- **Don't change the bucket** while segments are archived: the catalog keeps each object's key, but not the bucket. Changing `Prefix` only affects segments archived from then on.
- A segment is uploaded in one request, so at most 5 GiB (compaction keeps segments far smaller).
- The [ClickHouse migration](/operations/migration) copies local segment files only, so it refuses to start (and to cut over) while any segment is archived. Segments retention has removed don't count, even while a query still reads their objects.
- [Backups](/operations/backup) cover the metadata database, not segments; the archived objects are only as durable as the bucket. [Event data snapshots](/operations/snapshots) copy archived segments out of the bucket (checked against their MD5), so a snapshot restores without it; a restored server must not share the original's bucket and `Storage:Archive:Prefix` (see [Tiered storage on the restored server](/operations/snapshots#restore)). For data folder copies, turn on the bucket's versioning (or replication): it also lets you restore objects that retention deleted after a data folder backup you restore was taken, whose catalog still points at them.
