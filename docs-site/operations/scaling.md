# Scaling

TellTail runs in one of two modes.

| | Single node (default) | Scaled |
| --- | --- | --- |
| Events and spans | Embedded: DuckDB + Parquet in the data folder | ClickHouse |
| Users, keys, settings | SQLite in the data folder | PostgreSQL |
| Live tail between nodes | In-process | Redis |
| Nodes | One | Any number behind a load balancer |

A single node can also use ClickHouse (`Storage:Provider=ClickHouse`) or PostgreSQL (`Metadata:Provider=Postgres`) on their own; see [Migration](/operations/migration) to move existing data.

## Scaled mode

Every node needs:

```sh
Cluster__Enabled=true
Cluster__Redis=redis:6379
Storage__Provider=ClickHouse
Storage__ClickHouse__ConnectionString='Host=clickhouse;Port=8123;Database=telltail;Username=...;Password=...'
Metadata__Provider=Postgres
Metadata__ConnectionString='Host=postgres;Database=telltail;Username=...;Password=...'
```

- A node with `Cluster:Enabled=true` refuses to start with the embedded store or SQLite.
- Nodes are stateless. Alerts, [HTTP checks](/features/http-checks) and retention run on one node at a time (the leader, chosen with a PostgreSQL lock); if it stops, another takes over within seconds (`Cluster:LeaderCheckInterval`, default 5 s).
- Sign-in cookie keys are kept in PostgreSQL, so any node accepts any session.
- Live tail fans out through Redis pub/sub. Give each deployment its own Redis: nodes talk over a fixed channel.
- The load balancer must keep a browser on one node (a sticky cookie) and allow WebSockets on `/hubs/`.
- Connect to PostgreSQL directly, not through a transaction-pooling proxy.
- User changes (setup, user management, a single sign-on sign-in that creates or updates a user, a metadata restore) take a PostgreSQL lock one at a time across all nodes, and wait for it as long as another node holds it, not the command timeout: only the request being cancelled, or a server-side `statement_timeout` or `lock_timeout`, ends the wait (a 500 answer; a restore that `lock_timeout` ends is refused as busy, `409`). So a connection that broke without the server noticing, or a node frozen while holding the lock, holds back every user change until PostgreSQL notices: add `Tcp Keepalive=true` to `Metadata:ConnectionString`, and set `idle_in_transaction_session_timeout` on the server.
- `Cluster:NodeName` names the node in logs (default: the machine name).
- ClickHouse 24.3 or later; see [supported ClickHouse versions](/reference/configuration#supported-clickhouse-versions). The database is created if it doesn't exist, and its schema is created on startup.
- [Syslog](/ingest/syslog) listeners run on every node (syslog is pushed): balance their UDP and TCP ports across the nodes like the HTTP port, without stickiness.
- [GELF](/ingest/gelf) listeners run on every node too. Balance them the same way, but keep each sender's UDP flow on one node (Kubernetes Services and most network load balancers do), or chunked messages are lost; see [GELF scaled deployments](/ingest/gelf#scaled-deployments).
- [Kafka](/ingest/kafka#scaled-deployments) consumers run on every node in one consumer group: the broker spreads the partitions over the nodes and moves them when a node joins or leaves.
- [Object storage](/ingest/object-storage#scaled-deployments) inputs run on the leader only, carrying on from progress kept in PostgreSQL when the leader changes. Give every node the same `Ingest:S3` settings.
- [Event forwarding](/operations/forwarding#scaled-mode) runs on every node: each forwards the events it ingested itself, from queues in its own data folder. Give nodes persistent storage if queued events must survive losing a node.
- [Plugins](/features/plugins#scaled-mode) must be installed on every node, at the same path. Inputs run on the leader only; outputs and notifiers on every node.
- [Tenants](/operations/tenants#scaled-mode) run on every node, each with databases of its own on the same servers.

## Docker Compose

`packaging/scaled/compose.yaml` runs the whole stack: TellTail nodes, a Caddy load balancer with a sticky cookie, ClickHouse, PostgreSQL and Redis.

```sh
POSTGRES_PASSWORD=... CLICKHOUSE_PASSWORD=... docker compose -f packaging/scaled/compose.yaml up -d --build
```

| Variable | Default |
| --- | --- |
| `TELLTAIL_NODES` | `3` |
| `TELLTAIL_PORT` | `5341` (UI, API, HTTP ingest) |
| `TELLTAIL_OTLP_GRPC_PORT` | `4317` |
| `POSTGRES_PASSWORD`, `CLICKHOUSE_PASSWORD` | `telltail`: set your own before exposing it |
| `TELLTAIL_IMAGE` | `telltail:local` |

## Kubernetes (Helm)

The chart runs either mode. Each release publishes it to `oci://ghcr.io/odumpling/charts/telltail` and attaches the `.tgz` to the GitHub release; `packaging/helm/telltail` in the repository is the same chart. (Releasing from a fork: GitHub creates the `charts/telltail` package private, so make it public once in the package's settings, or install from the attached `.tgz`.) Build the image and push it where the cluster can pull it (`docker build --pull -t <registry>/telltail:<tag> .`; use a new tag for each build, as the chart pulls `IfNotPresent`), then:

```sh
# Single node: embedded store on a persistent volume.
helm install telltail oci://ghcr.io/odumpling/charts/telltail --version <version> \
  --set image.repository=<registry>/telltail --set image.tag=<tag>

# Scaled: N pods sharing external stores; the Secret holds their connection strings.
kubectl create secret generic telltail-stores \
  --from-literal=clickhouse-connection-string='Host=...' \
  --from-literal=postgres-connection-string='Host=...' \
  --from-literal=redis-connection-string='redis:6379,password=...'
helm install telltail oci://ghcr.io/odumpling/charts/telltail --version <version> --set mode=scaled --set replicaCount=3 \
  --set image.repository=<registry>/telltail --set image.tag=<tag> --set existingSecret=telltail-stores
```

- Instead of `existingSecret`, set `<store>.connectionString`, or `<store>.bundled.enabled=true` to run that store as a single in-cluster pod (small installs; its password is generated unless set). Stores: `clickhouse`, `postgres`, `redis`.
- `ingress.enabled=true` adds an Ingress with cookie affinity for live tail (`ingress.stickySessions`; preset for ingress-nginx and Traefik, other controllers need their own annotations).
- OTLP gRPC is on the Service's port 4317; use `service.type: LoadBalancer` to expose it, or `otlpGrpcIngress.enabled=true` for an Ingress on its own host (`otlpGrpcIngress.hosts`). Most controllers take gRPC only over TLS, so set `otlpGrpcIngress.tls`. The Ingress goes to its own Service, `<release>-otlp-grpc`, whose port is marked `h2c`: ingress-nginx gets its `backend-protocol: GRPC` annotation, Traefik the Service's `service.serversscheme: h2c` annotation, and `otlpGrpcIngress.serviceAnnotations` takes others.
- Both Ingresses get ingress-nginx's `proxy-body-size: 30m` (its default, 1 MB, refuses larger ingest batches; TellTail takes up to about 30 MB) unless their `annotations` set it.
- Scaled mode: `autoscaling.enabled=true` adds a HorizontalPodAutoscaler (`autoscaling.minReplicas`, `maxReplicas`, `targetCPUUtilizationPercentage`, `targetMemoryUtilizationPercentage`) that sets the pod count instead of `replicaCount` (the Deployment then has no `replicas`, so the first upgrade that turns it on briefly scales to 1 pod until the autoscaler acts: set `minReplicas` and upgrade when a dip is fine); it needs `resources.requests` and the cluster's metrics server. A PodDisruptionBudget lets node drains take down at most `podDisruptionBudget.maxUnavailable` pods (default 1) at a time; `podDisruptionBudget.enabled=false` drops it.
- `syslog.listeners` turns on [syslog](/ingest/syslog#scaled-deployments) listeners (`protocol`, `port`, optional `servicePort`, `format`, `timeZone`, `minimumLevel`, `properties`, `maxMessageSize`, `maxConnections`, `idleTimeout`, `firstMessageTimeout`, and for TLS `tlsSecret`, a `kubernetes.io/tls` Secret). Their ports go on their own Service, `<release>-syslog` (`syslog.service.type`, `annotations`, `externalTrafficPolicy`, `loadBalancerSourceRanges`), so they can be exposed apart from the UI. Pods run unprivileged: use container ports above 1023 and map `servicePort: 514`. `syslog.maxBufferedBytes` sets `Ingest:Syslog:MaxBufferedBytes`.
- `gelf.listeners` turns on [GELF](/ingest/gelf#scaled-deployments) listeners the same way (`protocol`, `port`, optional `servicePort`, `minimumLevel`, `properties`, `maxMessageSize`, `maxConnections`, `idleTimeout`, `firstMessageTimeout`, and for TLS `tlsSecret`), on their own Service, `<release>-gelf` (`gelf.service.*`, as for syslog); `gelf.maxBufferedBytes` sets `Ingest:Gelf:MaxBufferedBytes`. `POST /ingest/gelf` needs no listener: it goes through the main Service and Ingress.
- `templates.files` lists [template files](/features/templates#startup-apply) inline (file name → the document, as JSON text or YAML): the chart renders them into a ConfigMap, and pods restart when they change. Unless `templates.createOnly`, the rollups they declare are [managed](/features/templates#rollups-managed-by-the-startup-apply): removing one from `files` deletes it at the next start, as long as some template remains (with none, nothing is applied and managed rollups are kept; see [the guards](/features/templates#rollups-managed-by-the-startup-apply)).
  ```yaml
  templates:
    files:
      rollups.json: |
        {"kind": "Bundle", "version": 1, "rollups": [{"name": "Requests by level", "query": "select count(*) group by @Level", "interval": "5m"}]}
  ```
- `templates.configMap` instead names a ConfigMap of your own (not with `templates.files`) of [template files](/features/templates#startup-apply) (`kubectl create configmap telltail-templates --from-file=templates/signals/ --from-file=templates/alerts/`, or one bundle) that every pod applies as it starts; `templates.createOnly` and `templates.strict` set `Templates:CreateOnly` and `Templates:Strict`. Imports run one at a time across pods, and a pod applies its templates before it listens, so it waits, without a time limit, for an import running on another pod (a large one from the UI or the CLI, say) to finish. The chart's startup probe allows 5 minutes before the pod is restarted; other probes and orchestrators that check a starting node should allow for the wait too.
- Other configuration goes in `env`. Every value is listed in the chart's `values.yaml`.
- `helm status telltail` shows how to open it and create the admin.

## Sizing hints

- Ingest is batched: requests queue (`Ingest:QueueCapacity`, default 50000 events) and a single writer commits batches (`Ingest:BatchSize`, `Ingest:BatchDelay`). A full queue answers `429` with `Retry-After`, which OTLP exporters and most clients honor.
- Queries can be bounded with `Query:Timeout`, `Query:MaxRange` and `Query:MaxRows` so one heavy search can't starve others.
- Benchmarks and how to rerun them are in `bench/BASELINE.md` in the repository.
