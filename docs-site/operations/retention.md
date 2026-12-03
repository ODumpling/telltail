# Retention

Admins set how long data is kept under **Settings › Retention**:

| Setting | Default |
| --- | --- |
| Events | Forever |
| Spans | Forever |
| Audit log | 365 days |

Each is a number of days, or empty for forever. The policy is stored in the metadata database, so it survives restarts and applies to every node.

## When data is deleted

A retention pass runs at startup and then every `Storage:Retention:Interval` (default 1 hour). **Run now** on Settings › Retention (or `POST /api/retention/run`) runs one immediately. The last run's time and what it deleted show on **Settings › Storage**, next to storage usage.

Deletion is coarse, so data can outlive its cutoff for a while:

- **Embedded storage** keeps recent data in a hot table and periodically seals it into compressed Parquet segment files (`Storage:Seal:Interval`, default 15 minutes, or `Storage:Seal:MaxRows`, default 1,000,000 rows). Retention deletes whole segments whose newest event is older than the cutoff; rows still in the hot table wait for the next seal. Files are removed once no running query can still be reading them.
- **ClickHouse** tables are partitioned by day. Each pass sets the tables' TTL from the policy and drops whole daily partitions past the cutoff.

## API

```http
GET  /api/retention        → { "eventsDays": 30, "spansDays": 7, "auditDays": 365, "lastRun": {...} }
PUT  /api/retention        { "eventsDays": 30, "spansDays": 7, "auditDays": 365 }
POST /api/retention/run
```

Admin only; changes and manual runs are recorded in the audit log.
