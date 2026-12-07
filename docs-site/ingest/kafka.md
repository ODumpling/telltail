# Kafka

When your logs already go through a message queue, TellTail can read them from it. It consumes topics over the Kafka protocol, so it works with Apache Kafka and with compatible brokers such as Redpanda and managed Kafka services. It is off until you configure a consumer.

## Consumers

Each consumer reads one or more topics as a member of a consumer group. Configure consumers under `Ingest:Kafka:Consumers:<n>`; they are read at startup:

```sh
# CLEF from two topics, starting with what the topics already hold.
Ingest__Kafka__Consumers__0__Name=app-logs
Ingest__Kafka__Consumers__0__BootstrapServers=kafka-1:9092,kafka-2:9092
Ingest__Kafka__Consumers__0__Topics=orders-logs,payments-logs
Ingest__Kafka__Consumers__0__Format=Clef
Ingest__Kafka__Consumers__0__StartOffset=Earliest
Ingest__Kafka__Consumers__0__ApiKey=tt_...

# OTLP log requests written by an OpenTelemetry Collector's Kafka exporter, over SASL/SCRAM and TLS.
Ingest__Kafka__Consumers__1__Name=otel
Ingest__Kafka__Consumers__1__BootstrapServers=broker.example.com:9093
Ingest__Kafka__Consumers__1__Topics=otlp_logs
Ingest__Kafka__Consumers__1__Format=OtlpProtobuf
Ingest__Kafka__Consumers__1__SecurityProtocol=SaslSsl
Ingest__Kafka__Consumers__1__SaslMechanism=ScramSha512
Ingest__Kafka__Consumers__1__SaslUsername=telltail
Ingest__Kafka__Consumers__1__SaslPassword=...
Ingest__Kafka__Consumers__1__CaPath=/etc/telltail/kafka-ca.pem
```

`Topics` is a comma-separated list. A topic starting with `^` is a regular expression of topic names (`^logs\..*`), and matching topics created later are picked up. Every key is listed in the [configuration reference](/reference/configuration#kafka).

Each consumer has a consumer group of its own, `telltail-<Name>`, unless `GroupId` names one. Two consumers can share a group only when no topic can be read by both: consumers in one group split their topics' partitions between them, so each would read part of a shared topic with its own format and key. Startup refuses two consumers with one group whose topics are the same, a `^` pattern of one matching a topic of the other, or both patterns (whose overlap can't be told). The check is by group name within this server's configuration: it ignores `BootstrapServers` (two consumers of different clusters with one group and the same topics are refused too; give them different groups), and it can't see other deployments. A group belongs to the cluster, so deployments sharing a Kafka cluster share the default `telltail-<Name>` groups too, and split each other's partitions: set `GroupId` per deployment when they share one.

## Payloads

`Format` says what each message holds:

| Format | A message is |
| --- | --- |
| `Json` (default) | One or more lines, each a JSON object. A line with `@t` is read as CLEF, and any other line as generic JSON (as [`POST /api/ingest/json`](/ingest/http#generic-json) reads one event). An object that neither would accept is still kept, with its fields as properties, as the [agent](/ingest/agent) keeps it |
| `Clef` | One or more lines of CLEF, read as [`POST /ingest/clef`](/ingest/http#clef) reads them: an invalid line is skipped |
| `Text` | One event: the whole message, with its level and time taken from a leading level word and timestamp when it has them |
| `OtlpProtobuf` | An OTLP `ExportLogsServiceRequest` in binary protobuf, as the OpenTelemetry Collector's Kafka exporter writes with `encoding: otlp_proto` |
| `OtlpJson` | The same request in OTLP/JSON (`encoding: otlp_json`) |

Message keys and headers are ignored. A message with no value (a tombstone) is nothing. A message, line or OTLP log record that can't be read is counted (`telltail.ingest.kafka.records.malformed`) and skipped, as is a message larger than `MaxMessageBytes` (4 MiB by default). To be skipped, a message must still be fetched: the client's `receive.message.max.bytes` (100 MB by default) is raised to `MaxMessageBytes` + 1 MiB when that is larger, and setting it yourself (`Settings:receive.message.max.bytes`) below that is refused at startup. A message larger than `receive.message.max.bytes` can't be fetched at all and stops its partition, so keep it above the topics' `max.message.bytes`. A malformed message never holds up its partition: it is committed with the rest of its batch. There is no dead-letter topic. The count and the [metrics](#metrics) show that something was skipped; the message itself stays in the topic until the topic's retention removes it.

## API keys and processing

The events go through the same steps as [HTTP ingest](/ingest/http):

- With `ApiKey` set to the token of an API key with ingest permission, they are ingested as that key: its minimum level, applied properties, [parsing pipeline](/ingest/pipelines), [ingest filters](/ingest/filters) and [redaction rules](/ingest/redaction) apply, and the events record the key (`@ApiKeyId`).
- Without `ApiKey`, only the global pipeline, the global filters and the default redaction rules apply, as for [syslog](/ingest/syslog).
- `Properties` are added to every event, overriding properties of the same name.

If the key is unknown, revoked or lacks ingest permission, nothing is stored and no offsets are committed. The consumer retries with a back-off and the `inputs` health check is `Degraded` until the key is fixed. Keys are looked up every 10 seconds, so revoking a key stops the consumer within that time.

## Delivery

Messages are read in batches. A batch closes at `MaxBatchMessages` messages (1000), 16 MiB, or `MaxBatchDelay` (1 second) after its first message. The batch is stored durably, and only then are its offsets committed to the consumer group. Every message is therefore stored **at least once**:

- If a batch can't be stored (the store fails, the key is revoked), its offsets aren't committed. The consumer rewinds its partitions to the batch's first messages and tries again after a back-off of 1 second, doubling up to 30 seconds. A batch the store keeps refusing is tried again until it takes it, holding up its partitions; nothing is skipped, and the `inputs` health check says why. (Messages are checked and decoded before they are stored, so this means a store failing, not a bad message.)
- A rebalance, a node crashing, or a failed commit can store some messages twice. This happens when a batch was stored but its offsets weren't committed before its partitions moved to another member. Messages read but not yet stored when a partition is revoked are left to its next owner and are not stored twice.
- A node stopping gives the batch it is storing up to 10 seconds to be stored and committed, then leaves the group at once, so its partitions move to the other members without waiting for the session to time out. Only a batch that takes longer than that is stored again by the partition's next owner. Messages read but not yet in a batch being stored are left to the next owner.
- Where a partition starts when its group has no committed offset depends on `StartOffset`. `Latest` (the default) reads only new messages; `Earliest` reads everything the topic still holds. Committed offsets always win, so changing `StartOffset` later has no effect. To reread a topic, use a new `GroupId` or reset the group's offsets with your broker's tools.

Offsets are kept by the broker, in the consumer group, and not in TellTail. A [backup](/operations/backup) or restore doesn't affect them.

## Back-pressure

Consumers use the same ingest queue as HTTP ingest. While a batch takes more than a second to store, because the queue is full (`Ingest:QueueCapacity`) or the store is slow to commit it, the consumer pauses its partitions and stops fetching until it is stored. It keeps polling the broker meanwhile, so it stays in its group (however long the store takes, `max.poll.interval.ms` is never exceeded) and its partitions don't move to another member. A partition assigned to it meanwhile is paused too.

Each consumer runs on a thread of its own, not the shared thread pool: the client's calls block.

## Scaled deployments

Every node runs every configured consumer, in the same group. The broker's group protocol spreads the topics' partitions over the nodes and spreads them again when a node joins or leaves, using the cooperative-sticky assignor so that unaffected partitions keep reading. Throughput scales with the number of partitions: a topic with fewer partitions than nodes leaves some nodes idle. Nodes need no shared state beyond the broker. The client ID is `telltail-<node name>` ([`Cluster:NodeName`](/reference/configuration#cluster)).

A single node works the same way, as a group of one.

## Security

- `SecurityProtocol`: `Plaintext` (default), `Ssl`, `SaslPlaintext` or `SaslSsl`. SASL takes `SaslMechanism` (`Plain`, `ScramSha256`, `ScramSha512`) with `SaslUsername` and `SaslPassword`.
- With TLS, the broker's certificate is checked against the system's trusted CAs, or against the PEM file in `CaPath`.
- Other client settings go in `Settings:<name>`, under their librdkafka names: a client certificate (`ssl.certificate.location`, `ssl.key.location`), `client.rack`, fetch sizes, and so on. The settings above, the offset handling (`enable.auto.commit`, `enable.auto.offset.store`, `auto.offset.reset`, `group.id`, `client.id`), and the group membership the batching relies on (`group.instance.id`, `partition.assignment.strategy`) can't be set there. The client checks the settings at startup: an unknown name or a value it refuses stops the server, naming the consumer, rather than failing every time the consumer starts.
- Keep `SaslPassword` and `ApiKey` in environment variables or a secret store, not in `appsettings.json` in source control. Neither is ever written to the log.

## Metrics

Meter `TellTail.Ingest`, each metric tagged `input` (the consumer's `Name`):

| Metric | Meaning |
| --- | --- |
| `telltail.ingest.kafka.messages.consumed` | Messages read and done with (stored, or skipped as malformed) |
| `telltail.ingest.kafka.bytes` | Bytes of those messages' values |
| `telltail.ingest.kafka.records.malformed` | Messages, lines or OTLP log records skipped, by `reason`: `invalid` or `too_large` |
| `telltail.ingest.kafka.events` | Events read from messages and stored (before [ingest filters](/ingest/filters)) |
| `telltail.ingest.kafka.failures` | Failures, by `operation`: `store` (the batch is read again), `commit` (the batch was stored, and counted as consumed and stored, but may be read again), `client` (the client is restarted) |
| `telltail.ingest.kafka.lag` | Messages not yet read on the partitions this node reads, from the high watermarks last fetched |

The `inputs` health check (part of `/health/ready`) is `Degraded` while a consumer's last attempt failed. Its description names the consumer and the error. An error clears when a batch is next stored, or after a minute with no new one while the consumer has nothing to read (a node assigned no partition, as when there are more nodes than partitions, has nothing to store).

## Other brokers

Kafka-compatible brokers work as they are. Other message queues are not supported yet. The consumer is built on a small client interface, so another broker can be added as its own input type with the same batching, attribution and commit-after-store semantics. Until then, a broker's own connector can usually forward to a Kafka topic, or to [OTLP](/ingest/otlp) or [CLEF over HTTP](/ingest/http).
