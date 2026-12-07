# Object storage

Some pipelines write their logs to files in a bucket: a load balancer's access logs, a collector's archive, a batch job's output. TellTail can poll a bucket for new files and ingest their lines. It works with the S3 API, so it reads from AWS S3 and from S3-compatible services such as MinIO, Ceph, Cloudflare R2, and Google Cloud Storage (through its XML API with HMAC keys). It is off until you configure an input.

## Inputs

Each input reads one bucket, under an optional key prefix. Configure inputs under `Ingest:S3:Buckets:<n>`; they are read at startup:

```sh
# Gzipped JSON lines from AWS S3, credentials from the instance or pod role.
Ingest__S3__Buckets__0__Name=app-archive
Ingest__S3__Buckets__0__Bucket=acme-logs
Ingest__S3__Buckets__0__Prefix=app/
Ingest__S3__Buckets__0__Region=eu-west-1
Ingest__S3__Buckets__0__ApiKey=tt_...

# Text logs from MinIO, moved out of the way once read.
Ingest__S3__Buckets__1__Name=legacy
Ingest__S3__Buckets__1__Bucket=logs
Ingest__S3__Buckets__1__Prefix=incoming/
Ingest__S3__Buckets__1__ServiceUrl=https://minio.internal:9000
Ingest__S3__Buckets__1__ForcePathStyle=true
Ingest__S3__Buckets__1__AccessKeyId=telltail
Ingest__S3__Buckets__1__SecretAccessKey=...
Ingest__S3__Buckets__1__Format=Text
Ingest__S3__Buckets__1__AfterRead=Move
Ingest__S3__Buckets__1__MoveToPrefix=processed/
```

Every key is listed in the [configuration reference](/reference/configuration#object-storage).

- **AWS:** leave `ServiceUrl` unset. Set `Region` or let the SDK find it (`AWS_REGION`, the profile). Without `AccessKeyId`, credentials come from AWS's usual sources: environment variables, the shared profile, or an EC2 instance, ECS task or EKS pod role.
- **Other services:** set `ServiceUrl` to the service's address, without a user name or password (startup refuses one: set `AccessKeyId` and `SecretAccessKey`). Most self-hosted services need `ForcePathStyle=true`. `Region` defaults to `us-east-1` for signing, which they accept.

The credentials need `s3:ListBucket` on the bucket and `s3:GetObject` on the prefix. `AfterRead=Delete` also needs `s3:DeleteObject`, and `Move` needs `s3:PutObject` on `MoveToPrefix` as well.

## Files

`Format` says what each line of a file is:

| Format | A line is |
| --- | --- |
| `Json` (default) | A JSON object: CLEF when it has `@t`, otherwise generic JSON. An object that neither would accept is still kept, with its fields as properties |
| `Clef` | A CLEF event. An invalid line is skipped |
| `Text` | One event, with its level and time taken from a leading level word and timestamp when it has them |

- Files are gzip-decompressed as they are read when the key ends with `.gz` or the object's `Content-Encoding` or `Content-Type` says gzip (`Compression=Auto`, the default). `Gzip` and `None` force one or the other.
- Lines end at `\n` (a `\r` before it is dropped). Blank lines are skipped, and a UTF-8 byte order mark at the start is ignored.
- A line longer than `MaxLineBytes` (1 MiB by default) is cut to that length and the rest of it is skipped. A cut `Text` line is kept and marked `log.truncated = true`; a cut JSON or CLEF line can't be parsed, so it is skipped.
- A line that can't be read is counted (`telltail.ingest.s3.records.malformed`) and skipped.
- A file that can't be decompressed (corrupt, or not gzip after all) is given up. What was read of it before the error is kept, the failure is logged and counted, and the file isn't read again until it changes. It is never deleted or moved.
- A file is read up to `MaxObjectBytes` (10 GiB by default, decompressed): the lines up to there are stored and the file is given up the same way, so a runaway or malicious compressed file can't keep the input busy forever.
- Each event records where it came from in `log.file.path` (`s3://<bucket>/<key>`), like the [agent](/ingest/agent)'s file inputs. Keys ending in `/` (folder markers) are skipped.

Files are streamed a line at a time: a file of any size is never held in memory.

## API keys and processing

The same rules apply as for [Kafka consumers](/ingest/kafka#api-keys-and-processing). With `ApiKey`, the events are ingested as that key: its minimum level, applied properties, pipeline, filters and redaction rules apply. Without it, only the global ones apply. `Properties` are added to every event. If the key is unknown or revoked, nothing is stored and the input retries on every poll, with the `inputs` health check `Degraded`.

## Which files are read

Every `PollInterval` (1 minute), the input lists the objects under its prefix and reads those it hasn't read yet, oldest first (by last-modified time). An object is read again only when it changes, that is, when it gets a new ETag. A rewritten object is read from its start, so lines it shares with the old version are stored again.

`StartFrom` decides what happens to what the bucket already holds when the input first starts:

- `Now` (the default) skips every object last modified before that moment, so pointing an input at a large existing bucket doesn't ingest its history by accident. Note that a multipart upload's last-modified time is when the upload started: a large object whose upload started before the input did is skipped too. "That moment" is the service's time, taken from the `Date` of a listing, since objects' last-modified times are by its clock: a server clock that is off doesn't skip new objects or read old ones. A service that sends no `Date` gets the server's time less 5 minutes, so objects written in the 5 minutes before the input started are read too.
- `Beginning` reads every object under the prefix.

`StartFrom` applies once, when the input starts, and again only if it starts over. Changing the input's `Bucket`, `Prefix` or `ServiceUrl` starts it over: everything it recorded is forgotten. Writing the same `ServiceUrl` another way (the scheme's or host's case, the default port, a final `/`) is no change. The input's `Name` identifies its saved progress, so renaming it starts it over too.

`AfterRead` keeps read objects (`Keep`, the default), deletes them (`Delete`), or moves them to `MoveToPrefix` (`Move`: copied, keeping the rest of the key, then deleted). `MoveToPrefix` and `Prefix` must not overlap: neither may start with the other, or moved objects could be read again (`Prefix=logs/app` moving to `logs/` would take `logs/appapp.log` to `logs/app.log`). If a delete or move fails, it is tried again on the next poll, and the `inputs` health check is `Degraded` until it succeeds. A move is one copy, which S3 limits to 5 GiB: a larger object is read but left where it is (logged once), not moved.

The copy and the delete are conditional on the version read (its ETag: `x-amz-copy-source-if-match`, `If-Match`), so an object written again between being read and being deleted or moved is left alone and read again on the next poll. AWS S3 takes conditional deletes; a service that answers that it doesn't (`501`, `NotImplemented` or `InvalidArgument`; never a `412`, which is the condition doing its job) gets plain deletes from then on, and one that ignores the condition deletes whatever is there. On those, an object written again in that moment is deleted (or moved) unread, so don't let writers overwrite keys an input deletes or moves.

Two inputs on one bucket (the same `ServiceUrl` and `Bucket`) can't have overlapping prefixes, where one starts with the other: both would read, and store, the same objects, and one deleting or moving them would take them from the other. Nor can one input's `MoveToPrefix` overlap another's prefix (`MoveToPrefix=done` and another input's `Prefix=done/`), or another's `MoveToPrefix`: `Prefix=a/` and `Prefix=b/` both moving to `archive/` would move `a/x.log` and `b/x.log` to the same `archive/x.log`, the second overwriting the first. Startup refuses all of these, whatever `AfterRead` is. Any AWS endpoint (`https://s3.eu-west-1.amazonaws.com`, or one under `amazonaws.com.cn` or `amazonaws.eu`) counts as AWS here, the same as leaving `ServiceUrl` unset: a bucket name is partition-wide, and counting the partitions as one can only refuse more.

Each poll lists every object under the prefix, so its cost grows with the number of objects there, and so does the progress the input keeps (one row per object). Keep the prefix small: use `AfterRead=Delete` or `Move`, or a lifecycle rule that expires old objects. Rows of objects that disappear are dropped on the next poll.

## Delivery

Progress is saved in the metadata store: after each batch is stored (5000 events, or 16 MiB of lines; blank lines don't count), how many lines of the object are stored, and for an uncompressed object how many bytes they take; after the last batch, that the object is finished. Reading is **at least once**:

- If reading stops part-way (a dropped connection, a failed store, a restart, a new leader), an uncompressed object is downloaded again from the end of the last line stored (an HTTP range request); a compressed one is read again from its start, skipping the lines already stored. Only the batch that was being stored when it stopped can be stored twice. When leadership moves, or the server stops, the batch being stored gets up to 10 seconds to be stored and its progress saved, so it isn't stored again by the next leader.
- An object that can't be downloaded or read doesn't hold up the others. The failure is saved on its progress (with how many times in a row it failed and why), the next objects are read, and it is tried again after a back-off: on the next poll after one `PollInterval`, then two, four, and so on up to an hour. After 5 failures in a row it is given up; a try that stores some of it (a batch) starts the count over, so a large object on a flaky connection, read a bit further each time, is read to its end. It is given up at once when trying again won't help: access denied (a KMS key the credentials may not use), or archived (`InvalidObjectState`: Glacier and Deep Archive objects must be restored first). An object deleted since it was listed (`404`) is passed over quietly: the next poll lists what is there now. A given-up object is logged, counted (`telltail.ingest.s3.objects.failed`), kept (never deleted or moved), and not read again until it changes.
- `MaxObjectBytes` (10 GiB) caps what is read of an object, decompressed, however its lines run: past it, the lines read are kept and the object is given up (`too_large`), so a runaway or malicious compressed object (gigabytes of data without a newline, say) can't hold the input up.
- Only a failure to list the bucket, store events (an unusable `ApiKey` too) or save progress ends the poll; the next poll tries again from where it stopped. The `inputs` health check is `Degraded` until a poll succeeds; while an object is waiting to be tried again, or a delete or move fails; and once an object is given up, until another object is read to its end (in a later poll: the poll that gives it up is `Degraded` whatever it reads after it), after a restart or on a new leader too, from the saved progress.
- Saving progress never moves it back: a save from a leader that has just lost leadership (finishing its last batch while the next leader reads on) changes nothing if the saved progress is already further, or the object finished.
- An object that changes while it is being read (a new ETag) is read again in full on the next poll.

The progress isn't in [backups](/operations/backup): restoring an older backup would read, and store again, every object finished since. A restore leaves the progress as it is. [Migrating the metadata store](/operations/migration) copies it.

## Scaled deployments

Only the leader reads (the node that runs alerts and retention; see [Scaling](/operations/scaling#scaled-mode)), since two nodes polling one bucket would store every object twice. When the leader stops, the next one carries on from the saved progress within seconds (`Cluster:LeaderCheckInterval`). Every node must have the same `Ingest:S3` configuration: whichever node leads reads with its own.

## Security

- Keep `SecretAccessKey` and `ApiKey` in environment variables or a secret store, not in `appsettings.json` in source control. Neither is ever written to the log. On AWS, prefer a role over keys.
- Use an `https` `ServiceUrl` for services outside the host or cluster.
- Give the credentials read access to the prefix only, plus delete or write access to what `AfterRead` needs.

## Metrics

Meter `TellTail.Ingest`, each metric tagged `input` (the input's `Name`):

| Metric | Meaning |
| --- | --- |
| `telltail.ingest.s3.objects.read` | Objects read to their end |
| `telltail.ingest.s3.objects.failed` | Objects given up as unreadable, by `reason`: `corrupt` (not gzip, or corrupt), `too_large` (over `MaxObjectBytes`), `refused` (access denied, archived) or `failures` (failing 5 times in a row) |
| `telltail.ingest.s3.bytes` | Bytes of the objects read, as stored (compressed when they are) |
| `telltail.ingest.s3.records.malformed` | Lines skipped, by `reason`: `invalid` or `too_long` |
| `telltail.ingest.s3.events` | Events read from objects and stored (before [ingest filters](/ingest/filters)) |
| `telltail.ingest.s3.failures` | Failures, by `operation`: `list`, `read` (downloading or reading an object), `after_read` (deleting or moving it) or `store` |
| `telltail.ingest.s3.objects.pending` | Objects the last poll found to read and not yet read (on the leader) |
