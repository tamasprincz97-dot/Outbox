# Chapter 9: Local Queues and the Other Transports

## Core Idea
Every Wolverine app already has in-process **local queues** (built on `System.Threading.Channels`); brokers plug in through add-on NuGet packages that all share the same endpoint model (Endpoint / IListener / ISender, buffered-inline-durable modes, error rules, partitioning). Choose a broker for ops fit; the programming model stays the same. Your production transport is RabbitMQ (ch08); this chapter covers local queues and gives a comparison for the rest.

## Local Queues
- Default routing: any message type with a handler is published to a local queue named after the message type (unordered, parallel up to max(ProcessorCount, 5)), unless explicit routing or `[LocalQueue("important")]` / `opts.PublishMessage<M>().ToLocalQueue("important")` says otherwise. Cascading messages obey the same rules.
- Modes: only `BufferedInMemory` (default) or `Durable`. `ProcessInline()` on a local queue throws `NotSupportedException`; for one-at-a-time use `Sequential()`.
- Durable local queues persist in the inbox first (survive restarts): `opts.Policies.UseDurableLocalQueues()` or `opts.Policies.AllLocalQueues(x => x.UseDurableInbox())`.
- Circuit breaker only on durable local queues (6.36 throws at startup otherwise).
- No redelivery exists locally, so `WithInMemoryIdempotency()` is rejected.
```csharp
opts.LocalQueueFor<Message1>().UseDurableInbox().Sequential();
opts.LocalQueue("two").MaximumParallelMessages(10).UseDurableInbox();
opts.Policies.ConfigureConventionalLocalRouting()
    .Named(t => t.Namespace!).CustomizeQueues((t, q) => q.Sequential());
await bus.EndpointFor("highpriority").SendAsync(evt);      // explicit local queue
await bus.ScheduleAsync(msg, 30.Days());                   // needs durability to survive restart
```
- `IConfigureLocalQueue` lets a handler/message configure its own queue (handy with sticky handlers / `MultipleHandlerBehavior.Separated`).
- `PublishToPartitionedLocalMessaging("orders", 4, ...)` gives per-key ordering inside one process (ch07).
- Use local queues for: in-process fan-out of domain events, background work from HTTP endpoints, batching (`BatchMessagesOf<T>` targets a local queue), retry/requeue targets. (MassTransit mediator/in-memory transport equivalent.)

## Comparison Table
| Transport (NuGet) | Typical use | Listen modes | Native scheduling | Ordering / partition | Dead letter | Notes |
|---|---|---|---|---|---|---|
| Local (built in) | in-process work | buffered, durable | via outbox | partitioned local queues | DB dead letters | no broker |
| TCP (built in) | dev/test, simple service-to-service | buffered | via outbox | none | DB | batched raw sockets, no security |
| RabbitMQ (`WolverineFx.RabbitMQ`) | general production broker | inline (default), buffered, durable, NativeAck | no (use outbox) | sharded queues, group-id partitioning, exclusive node | native DLX, enhanced, recovery | see ch08 |
| Azure Service Bus (`WolverineFx.AzureServiceBus`) | Azure cloud | inline, buffered, durable | yes (native) | sessions via `GroupId`, `ExclusiveNodeWithSessionOrdering` | native DLQ, recovery | topics/subscriptions, emulator, `MessageTooLargeException` |
| Amazon SQS (`WolverineFx.AmazonSqs`) | AWS queues | inline, buffered, durable, NativeAck | native `DelaySeconds` up to 15 min (standard) | FIFO queues with group id (no NativeAck on FIFO), fair queues | native DLQ, recovery | large messages via S3 claim check, `ListenToSqsQueue` |
| Amazon SNS (`WolverineFx.AmazonSns`) | fan-out publishing | publish only | n/a | n/a | n/a | no listening (SNS to SQS), no request/reply |
| GCP Pub/Sub (`WolverineFx.Pubsub`) | GCP | inline, buffered, durable | outbox | sharded topics, dedup id | dead lettering | subscription-level dedup |
| Kafka (`WolverineFx.Kafka`) | event log, high volume | inline, buffered, durable | outbox | partition key from `GroupId`, by-key concurrency | no native DLQ concept in broker; Wolverine DLQ/DB | "Requeue" behaves like inline retry; no NativeAck; replay, schema registry serializers, idempotent producer |
| Pulsar (`WolverineFx.Pulsar`) | multi-tenant streaming | inline, buffered, NativeAck | outbox | sharded topics | DLQ | `AcknowledgeCumulative` incompatible with NativeAck |
| NATS (`WolverineFx.Nats`) | lightweight messaging, JetStream | core + JetStream | outbox | sharded subjects | DLQ | JetStream `duplicate_window` dedup, `AckWait` renewal |
| MQTT (`WolverineFx.Mqtt`/`.MQTT`) | IoT | buffered | outbox | none | n/a | requires MQTT v5; two mutually exclusive packages |
| Redis Streams (`WolverineFx.Redis`) | existing Redis infra | inline, buffered, durable, NativeAck | native scheduled (5.10) | sharded streams | DLQ stream | broker has no unacked clock; read-batch not a cap |
| PostgreSQL / SQL Server / SQLite / MySQL | DB-backed queues (`WolverineFx.Postgresql` etc.) | durable polling, optional `LISTEN/NOTIFY` (6.50) | yes, optimized for many | deterministic queue ordering, sharded queues | DB | no extra broker; ideal with EF Core + Npgsql stack |
| SignalR (`WolverineFx.SignalR`) | server-to-browser push | n/a | n/a | n/a | n/a | built for CritterWatch |

Cross-cutting transport facts:
- Startup: every broker transport retries connect/provision every 5s up to `opts.BrokerInitializationTimeout` (default 2 minutes; 6.31).
- Brokers with an unsettled-delivery clock (SQS visibility, ASB lock, GCP ack deadline, NATS AckWait) get automatic lease renewal in NativeAck mode; RabbitMQ and Redis Streams have none.
- Native dedup beats in-memory: SQS FIFO `DeduplicationId`, JetStream `Nats-Msg-Id`, Pub/Sub dedup id. RabbitMQ has none, so use the durable inbox or an idempotent handler.
- Dead letter metadata headers (`exception-type`, `exception-message`, `failed-at`, ...) are added by all transports; `EnableDeadLetterQueueRecovery()` exists for Rabbit, SQS, ASB.
- Multi-broker, multi-tenant, and `UseSharded*()` / `PublishToSharded*()` extensions exist across the ten partition-capable transports.
- Building a new transport: implement `ITransport`, `Endpoint`, `IListener`, `ISender` and run the `SendingCompliance` suite.

## Mental Models
- Use local queues when the work stays in the process; use durable local queues when it must survive a restart.
- Use the DB-backed (PostgreSQL) transport when you want queue semantics without another moving part and have low-to-moderate volume; it shares the outbox store.
- Use Kafka for replayable event logs, not for work queues needing requeue/DLQ semantics.
- Use native scheduling transports (ASB) if you schedule a lot; otherwise durable outbox scheduling.

## Anti-patterns
- Unbounded named local queues created dynamically.
- Expecting Kafka requeue, or SNS request/reply.
- Buffered local queues for work that cannot be lost.
- Assuming a feature on one transport (native ack, dedup, delay) exists on all.

## Key Takeaways
- Local queues are a first-class transport; make them durable when the work matters.
- Transports differ in delay, dedup, ordering and ack semantics; read the capability row before porting a pattern.
- For this migration, RabbitMQ + PostgreSQL outbox covers the stack; the PostgreSQL transport is a possible RabbitMQ-free path for low-volume or scheduled workloads.

## Connects To
ch06 (routing and scheduling), ch07 (modes, partitioning), ch08 (RabbitMQ).

## Source pages
- docs/guide/messaging/transports/local.md, index.md, tcp.md, kafka.md, nats.md, pulsar.md, mqtt.md, redis.md, signalr.md, sns.md, broker-health-probes.md
- docs/guide/messaging/transports/azureservicebus/index.md, scheduled.md, session-identifiers.md
- docs/guide/messaging/transports/sqs/index.md, scheduled.md, fifo-queues.md
- docs/guide/messaging/transports/gcp-pubsub/index.md
- docs/guide/durability/postgresql.md (PostgreSQL messaging transport), mysql.md, sqlserver.md, sqlite.md
