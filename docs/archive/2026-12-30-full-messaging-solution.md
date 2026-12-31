> **Archived on 2026-12-30.** First draft: a full solution in stages, each behind a condition.
> [The messaging library](../design/2026-12-30-messaging-library.md) replaces it. The text below is unchanged.

# From an outbox to a messaging solution

**Design proposal · 30 December 2026 · [Outbox at `3dce3a3b`](https://github.com/tamasprincz97-dot/Outbox/tree/3dce3a3b3c95675ba201db6085455508b911e4d6)**

## 1. Recommendation

**Keep the outbox and inbox usable on their own. Defer a full bus.** Once the existing Npgsql path meets condition 1, the smallest useful addition is an optional RabbitMQ receive host. Start with one queue, one contract, one handler and one PostgreSQL database. An application should be able to stop there.

Consider a shipping service that receives `OrderPlaced`. It must reserve one shipment, record that it handled the event and stage an outgoing event together. If PostgreSQL commits and the connection fails before acknowledgement, RabbitMQ can deliver the order again. The retained inbox marker must prevent a second shipment. The host earns its place by owning this failure path and by letting several ready orders share a commit without waiting for a full group.

The performance question is whether grouping reduces the cost per **committed business effect** without making sparse traffic slower or making healthy orders wait behind a failed one. The historical measurements in §4 justify an experiment. They establish neither a production rate nor a migration advantage.

## 2. When to expand

**Recorded decisions.** [Design v2, §§3 and 10.4](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/design/2026-12-29-design-v2.md#104-a-full-messaging-library) governs the eight existing steps. [Q30](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/design/2026-12-26-adoption-questions-q5-q30.md#q30-evidence-needed-before-a-full-messaging-library) describes the intermediate host. The **stages** below are proposals. They leave the existing **steps**, release policy and core dependencies unchanged.

| Condition | Required evidence | Status at the design baseline |
|---|---|---|
| 1. Proven | Npgsql passes Q22 on a C7 machine, including the soak. The outage test loses no events and doubles no effects. Publish the memory figures. | Outstanding. The standard session excludes the outage tests. |
| 2. Used | Two applications in production for three months, at least one outside the owner's projects | Unverified |
| 3. Requested | Three users identify a concrete need the adapters cannot meet | Unverified |
| 4. Affordable | A second maintainer or fixed weekly budget, and no open correctness defect | Unverified |

Condition 1 permits consideration of the small host with limited retries, clean shutdown and no routing rules or sagas. Expansion requires all four conditions together (A21). A documented need of the owner's could replace 2 and 3. C22 records no such need. If 2 and 3 remain unmet at the 12-month review, keep the outbox and inbox focus. Repairs always proceed (B9). A missed performance target limits the claims and scope but does not itself block a library release (C9).

| Direction | Gain | Cost |
|---|---|---|
| Keep the current library | Existing bus users retain their endpoints and operational tools | Direct-client users own reconnection, backpressure and settlement |
| Add a small host after proof | Direct-client users can share one tested receive loop | The project owns queue compatibility, failure handling and upgrades |
| Build a full bus | One programming model across more workflows | Every routing, scheduling and workflow contract adds long-term support obligations |

**Recommendation.** Keep the current scope until the proof is available. If a team can already meet its needs with an adapter, keep that integration. Use the Step 7 comparison to decide whether to recommend migration. The existing [README](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/README.md) correctly directs teams needing a full bus elsewhere.

## 3. What exists and what is missing

MassTransit provides consumer and bus outboxes, while Wolverine provides durable endpoints and transactional handler middleware. Both provide routing, retries, correlation, scheduling and testing facilities. See [MassTransit outbox](https://masstransit.massient.com/concepts/outbox) and [Wolverine durability](https://wolverinefx.net/guide/durability/).

Outbox at `3dce3a3b` tests MassTransit 8.5.12 and Wolverine 6.59.1. Adapter dependency ranges are MassTransit `[8.3.6,9.0)` and Wolverine `[6.59.1,7.0)`. Step 7 calls for comparing Wolverine 6 and 7. The pinned comparison project contains the five MassTransit arms.

| Capability | MassTransit | Wolverine | Outbox today / proposed gap |
|---|---|---|---|
| Durable outbox and inbox | Bus and Consumer Outbox | Durable inbox/outbox | PostgreSQL, explicit transactional staging and deduplication. Partial outage isolation is Step 6. |
| Receive and dispatch | Receive endpoints, consumers | Listeners, handlers | `InboxProcessor` and sample loops. Native host and dispatch, stage 1. |
| Grouped consumption | Batch consumers | Batch handlers | `ProcessBatchAsync` and MassTransit adapter. Native worker, stage 1. |
| Topology | Endpoint provisioning | Automatic or explicit provisioning | Publishing exchange helper. Receive queues and bindings, stage 1. |
| Retry and diagnostics | Retry, redelivery, error queues | Exception policies, dead letters | Dispatcher retries/replay and consumer examples. Limited broker retries in stage 1, migration diagnostics in stage 2. |
| Testing | Test harness | Tracked sessions | Internal tests and samples. Public behavioral harness, stage 2. |
| Send and publish | Addressed send, publish | Send, publish, routing | Fixed per-type destinations, including `SendToQueue`. Per-message destination, stage 3. |
| Scheduling | Schedulers, transport delay | Scheduled messages | AMQP 1.0 per-type delay. Durable per-message schedule, stage 4. |
| Sagas | State machines and repositories | [Stateful saga handlers](https://wolverinefx.net/guide/durability/sagas) | None, stage 5. |
| Request/reply | Request clients | Invoke and request/reply | None, stage 6 if needed. |
| Transport and ordering | Multiple transports | Multiple transports | RabbitMQ, Kafka, NATS publishers. Additional receivers and ordering, stage 7. |

**Adapter limits.** With MassTransit `InboxFilter`, enlist business changes and outgoing events in the same inbox transaction. Wolverine `UseHandlerInbox` requires Eager EF transactions with database message storage. Cascading returns, Wolverine-native sends, saga and batch handlers have restrictions. Stage outgoing events explicitly through Outbox. A returned Wolverine message uses its native publishing path. The framework adapters have distinct transaction and transport guarantees. The existing wire formats send to framework consumers. Reading MassTransit messages in the new host is separate Stage 2 work. See the [integration guide](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/guide.md#inbox-transactions) and [package versions](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Directory.Packages.props).

## 4. Where the time goes, and what follows from it

### What has been measured

These are median first handler entries per second while draining a burst over five rounds on a Windows workstation. The [December matrix](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/performance/e2e-matrix-results-2026-12-04.md) used local Docker services, durable commits, 8 KiB JSON and four concurrent dispatcher batches. The [RabbitMQ measurements](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/guide.md#processing-deliveries-in-groups) used a classic queue and prefetch 256. The proposed quorum endpoint has different failure handling.

| Consumer setup | RabbitMQ 0.9.1 | Kafka (Confluent) | NATS JetStream |
|---|---:|---:|---:|
| 1 worker, one delivery per transaction | 531/s | 413/s | 430/s |
| 8 workers, one delivery per transaction | 2,671/s | 1,974/s | 2,179/s |
| 16 workers, one delivery per transaction | 3,970/s | 2,913/s | 3,403/s |
| 8 workers, groups of up to 16 | 7,554/s | 6,821/s | 4,773/s |

- Inbox transaction time fell from about 2.0 to 0.49 ms per message with groups of up to 16. Handlers inserted one business row per message. Sustainable capacity and completion latency remain unproven.
- At 3,000 offered events/s on WSL2, WAL syncs occupied 0.71–0.91 of the loaded interval. Durable control groups averaged about 2.1. Sync cost and group occupancy varied across the [WSL2 trials](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/performance/quiet-session-wsl-2026-12-07.md).
- The historical [512 B publisher comparison](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/guide.md#L2924-L2932), batch size 100, reported 2,811/s and 27.5 KB allocated per message through the MassTransit publishing adapter, versus 7,408/s and 3.5 KB through the direct RabbitMQ adapter. Both include consumer work in the same process. Step 7 must compare complete systems. In a separate November Windows run at 512 B with one delivery at a time, Wolverine reached 630/s and Outbox 488/s ([Q24](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/design/2026-12-26-adoption-questions-q5-q30.md#q24-the-gain-that-justifies-a-migration)). This case stays in the comparison.

### Where grouping helps

Npgsql can claim markers, batch business rows and events, then commit in three round trips and one durable commit shared across the group. One separate SQL operation per delivery takes 18 trips for 16 deliveries, including the claim and commit. EF saves can add savepoints. Group occupancy depends on load. PostgreSQL also groups commits into WAL syncs, so sync counts need not fall proportionally.

### Rules for features

1. Keep one durable business transaction per group. Include inbox markers, state and outgoing effects in it.
2. Combine statements when their dependencies permit it. Measure the extra trips required by a feature, including saga state reads and writes.
3. Take waiting deliveries up to the cap without waiting to fill the group.
4. Resolve handler and serializer registrations at startup. Resolve scoped handler instances for the transaction scope.
5. Reuse stored payload bytes wherever the wire format permits.
6. Bound prefetch, workers, group size, buffered bytes and open transactions. Release pooled resources deterministically.
7. Screen the overhead of disabled features and profile allocations, pauses and CPU before adding hot-path optimizations.

## 5. How the receive host works

```mermaid
flowchart LR
    B{{RabbitMQ}} --> E[Receive endpoint]
    E --> W[Group worker]
    W --> I[Inbox processor and session]
    I --> H[Typed handlers]
    H --> O[Outbox writer]
    I --> DB[(PostgreSQL)]
    O --> DB
    DB --> D[Dispatcher] --> B
    I -->|Success or duplicate| W -->|Individual settlement| E
```

**A group on the normal path [proposed]**

1. Receive with manual acknowledgement. Validate identity, type and content format. Decode or copy the body before the callback returns. Never retain client-owned memory.
2. Take up to 16 available deliveries without waiting. [`InboxProcessor.ProcessBatchAsync`](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox/Inbox/InboxProcessor.cs#L175-L229) takes one `int consumerId` and a `Guid[]`, so group by consumer ID.
3. Claim markers. The processor owns the transaction. Skip committed markers and run only the first matching delivery for each ID in `NewMessageIds`.
4. Run handlers serially in a fresh scope per attempt. Enlist business rows and events. Use `outbox.For(session, batch)` and set-based SQL to combine writes. Separate SQL calls add round trips.
5. Commit once for new claims. The Npgsql session already wakes the dispatcher after committing outgoing events. An all-duplicate group skips business work.
6. After the processor returns successfully, acknowledge all corresponding deliveries individually, including duplicates.

The [RabbitMQ group sample](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/guide.md#rabbitmqclient-in-groups) uses one type, consumer ID and set-based operation. The current API requires that the host supply lifecycle management and handlers supply grouped SQL.

### Packages [proposed]

| Package | Content |
|---|---|
| `Princz.Messaging.RabbitMq` | Handler registration, group execution, topology and settlement using the existing inbox |
| `Princz.Messaging.Testing` | Handler test harness in stage 2, subject to approval |
| `Princz.Messaging.Sagas` | Deferred to stage 5 |

Start with one optional RabbitMQ package above the existing packages. Extract a shared runtime only when a second receiver demonstrates what can be shared. Register one handler per type per queue. Independent subscribers have separate queues and IDs. Ordering is unspecified.

### Possible API [proposed, illustrative]

```csharp
builder.Services.AddMessaging(m => m.Endpoint("shipping", e =>
{
    e.MaxGroupSize = 16;
    e.Workers = 8; // One subscription with prefetch 128
    e.Handle<OrderPlaced, ShipOrder>("orders.placed.v1", "ship-order");
}));

public sealed class ShipOrder(IOutbox outbox) : IMessageHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced message, MessageContext context, CancellationToken ct)
    {
        await outbox.For(context.Session).InsertAsync(new ShipmentRequested(message.OrderId), ct);
    }
}
```

The registration and handler interface are sketches. `IOutbox` is the Npgsql API. This example stages one request per call, so its inserts still cost a round trip each. Handlers borrow the session for their call, leaving commit, rollback and disposal to its owner. Propose `IGroupHandler<T>` for set-based work, with singleton execution for failure isolation.

### Handling a failed group [proposed]

| Outcome | Action |
|---|---|
| Malformed message or unregistered type | Reject without requeue into the durable dead-letter path before claiming, with diagnostic details |
| Completed transaction or retained duplicate | Ack each delivery separately |
| Confirmed rollback after a message-specific failure in a group of two or more | Dispose the group attempt and retry each delivery once in a fresh scope and session. Apply the singleton rule below |
| Message-specific failure on one delivery | Reject with requeue so the broker counts the failure toward the delivery limit |
| Database connection unavailable | Return unsettled deliveries with `nack(requeue: true)` and backoff. Stop single-delivery fallback when the database becomes unavailable |
| Commit outcome unknown | On a live channel, nack with requeue and delay. Otherwise allow broker redelivery. Alert if repeated. On redelivery, let a fresh inbox claim establish whether the old marker committed |
| Shutdown cancellation or channel generation lost | Stop handling those deliveries. Close or retire the owning channel to permit redelivery |

Track callback entry and successful return. A failure before entry, loss of a database connection or a shared dependency fault calls for bounded backoff and an endpoint health signal. After the callback succeeds, a commit or disposal error may hide a successful commit. In that case use delayed redelivery with the same IDs. Never split the group solely because the processor threw. Follow [RabbitMQ acknowledgement rules](https://www.rabbitmq.com/docs/confirms). Never settle an old tag on a new channel. Bound group attempt, fallback, backoff and settlement below the acknowledgement deadline. Pause and report repeated endpoint-wide faults.

Rollback and singleton retry avoid per-delivery savepoints. Discard mutable attempt state and rebuild handler inputs on retry. Handlers can repeat even with group size one. Use outgoing events and idempotent downstream operations for external effects.

## 6. The stages

M and L indicate relative effort. The conditions in §2 govern the scope.

### Stage 0. Meet condition 1

Follow the existing plan. Step 8 remains an owner decision after Step 7. Q30 requires the proven Npgsql path, soak, published memory figures and outage evidence with no lost or doubled business effects.

### Stage 1. Small RabbitMQ receive host (L, after condition 1)

- **Wire contract.** Today the RabbitMQ publisher uses `wire.TypeName` when supplied and otherwise the local numeric type ID (`RabbitMqOutboxPublisher.TypeOf`, `OutboxWireText.TypeName`). Propose an opt-in, explicit, versioned type alias, independent of the CLR class and storage ID. Cache it in the producer and resolve it in the reader with explicit registration of codec, supported schema and matching exchange/binding. Retain legacy numeric publishing. Upgrade readers first with unambiguous legacy aliases scoped to producer contract or queue. Test pending rows, queued messages and rollback. Ambiguous aliases require separate routing or coordinated migration.
- **Identity.** The outbox row ID, transport `MessageId` and business operation ID serve different purposes. The publisher sends `OutboxStoredMessage.WireId`, which can be a repeated outside ID for different rows by design (C13). Use a nonempty GUID that stays the same on every delivery of an event. Native readers validate it and enforce consistency with `IOutboxEvent.OutboxMessageId` when applicable. Distinct intended effects require distinct message IDs, while repeat sends of one logical ID to the same consumer are deduplicated. Each service has its own inbox. Preserve `(message_id, consumer_id)` keys across wire and handler versions and adapter migration. Map each logical subscription to a stable integer and reject collisions at startup. `InboxConsumerId.Name` binds one ID per CLR type. Use explicit IDs if one class has independent subscriptions. Use the sent-time overload for outside IDs, passing an unknown time when necessary.
- **Own the endpoint lifecycle.** Use explicit topology, typed handlers, bounded queue and workers, scoped services and health metrics. Keep callback dispatch and settlement serial, with `multiple: false` for ack and nack. Retire the channel after uncertain settlement. Fence pending deliveries and workers by channel generation. Recover from channel errors, consumer cancellation and network loss. See the [RabbitMQ .NET client API guide](https://www.rabbitmq.com/client-libraries/dotnet-api-guide).
- **Topology.** Propose RabbitMQ 4.3 or later with durable quorum queues and persistent publications. Provision the dead-letter exchange, durable queue and binding first. Verify effective policies and fail startup on incompatibility. Add bindings explicitly, leaving removal to operators. Set a finite delivery limit, bounded queue capacity, `dead-letter-strategy=at-least-once` and `overflow=reject-publish`. Verify required broker features. If the dead-letter target is unavailable, the source queue can retain messages and apply backpressure. Alert on retained messages and expect duplicate dead letters. See [quorum queue dead lettering](https://www.rabbitmq.com/docs/4.3/quorum-queues#dead-lettering).
- **Retries.** Use broker delayed retry `all` with configured minimum and maximum delay and delivery limit. Under [RabbitMQ 4.3 quorum rules](https://www.rabbitmq.com/docs/4.3/quorum-queues#delayed-retry), `nack` with requeue leaves the delivery count unchanged. `reject` with requeue and loss of the channel with outstanding deliveries count against the limit. Earlier versions count `nack` too. Budget for repeated restarts.
- **Stop condition.** Pass the applicable host tests in §§7–8 with the actual endpoint, including topology and retries. The sample tests in `ConsumerOutageTests` are useful starting evidence, with RabbitMQ 4.4 and a single handler.

### Stage 2. Make migration and testing practical (M)

Q30 covers the small host. An early Stage 2 requires a separate decision.

- Add structured failure logs by message ID, consumer ID, queue and error cause. Redact payloads, headers and exception details that may contain private data.
- Provide an in-memory handler test fixture and a recording publisher with failure injection, and real PostgreSQL/RabbitMQ tests for durability.
- Add an explicit MassTransit receive profile for the tested envelope and raw JSON configurations. Preserve the existing MassTransit inbox key rules for `IOutboxEvent` and ordinary messages (`MT-OriginalMessageId` where applicable, otherwise `MessageId`, rejecting detectable scheduled redeliveries without an original ID). Use the sent-time overload of `InboxProcessor` for ordinary outside IDs. Verify envelope type URNs, content type, headers, binding conventions, consumer ID and replay compatibility before claiming migration support.
- Rehearse the [migration and rollback](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/switch-from-masstransit.md). Pause every instance of the endpoint. Resolve consumed rows that still owe outgoing messages. Verify original IDs against body IDs, import unexpired markers with their delivery times and preserve a separate integer for each consumer, message type and queue. Keep the reverse mapping. Refuse ambiguous raw redelivery identities.
- Stop after a successful cutover and rollback rehearsal. Stages 3–7 depend on the full expansion criteria in §2 and a concrete need.

### Stage 3. Send to a queue chosen by the caller (M)

Fixed routes already work through `SendToQueue`, or an empty `Exchange` and a routing key (`docs/guide.md`). The gap is a per-message destination.

- Store a route name in the publishing transaction, potentially in `metadata` (proposed). Raise the metadata version so version-aware older dispatchers defer these rows. Upgrade every dispatcher before enabling writers. Block rollback to versions that ignore metadata until all affected rows, including replayable ones, have drained. Unknown routes must never fall back to the type default. Validate against a bounded, consistent route registry. Preserve route and message id on retry and replay.
- The Step 6 design maps type to destination with `DestinationForType` and marks paused rows for early claims. Resolve the actual destination per row for sending, pausing, probing, release and sweep. Different routes to one queue must share its isolation name. Measure the claims before settling index changes.
- A command to a queue requires mandatory routing and confirmation. Refuse `AllowNoSubscribers`, as existing fixed queue mappings do. A confirmation alone can also mean the message was unroutable ([RabbitMQ confirms](https://www.rabbitmq.com/docs/confirms)).

**Stop condition.** Test two routes for one type, a hanging and a healthy queue, missing queues, retries, replay, rolling upgrade and regression of fixed routes.

### Stage 4. Scheduled messages (M, when a real application needs them)

Today AMQP 1.0 offers `DeliveryDelayForType`. A general scheduler must hold an individual message durably until its due time, with scheduling atomic with business writes.

`next_retry_at` is mutable retry state. The due lane includes rows deferred without an attempt and classifies failures differently from the fresh lane. The Step 6 design also uses it for paused destinations. Reuse risks replay age measured from the id, pinned old partitions and misleading age alarms (`OutboxStorageLayout.cs`, `OutboxPartitioning.cs`, `OutboxDispatcher.cs`).

Start with an application-owned scheduled-work table recipe. A future library scheduler could use the same model. Persist the intended work, UTC due time, generation and unique scheduling key in the business transaction. When due, lock a bounded group, construct the final events with fresh time-ordered IDs, insert them into the outbox and record those IDs on the schedules in one transaction. An `IOutboxEvent` keeps its own ID. After an ambiguous commit, lock and reread the scheduling key before generating another event. This adds a promotion commit per group and protects ordinary dispatch from long-term timers. Cancellation wins only before promotion. Recipients check generation or business state to reject obsolete reminders.

Measure lateness from the due time, including polling and backlog. Test restart at promotion, concurrent cancellation, far-future reminders across partition maintenance, retry, replay and bursts of 100,000 reminders beside ordinary traffic.

### Stage 5. Sagas (L)

Use choreography for small independent flows. Orchestrate when persistent status, deadlines and compensation matter. Use plain C# transitions and a PostgreSQL table per saga type. Each participant owns its business rules.

This example assumes inventory and payment services can reserve durable stock and funds until explicitly released or finalized. Its pivot is order approval after both holds are confirmed.

| Service | Local transaction | Compensation | Type |
|---|---|---|---|
| Orders | Create pending order and request stock hold | Mark cancelled after releases finish | Compensatable |
| Inventory | Atomically reserve stock for order | Release this hold | Compensatable |
| Orders | Record the stock hold and request a funds hold | Request stock release | Compensatable |
| Payment | Atomically reserve funds for order | Release this hold | Compensatable |
| Orders | Approve after both holds, issue finalize commands | Forward recovery from now on | Pivot |
| Inventory and Payment | Each finalizes its own guaranteed hold and replies | Retry until confirmed | Retriable |
| Orders | Record completion after both confirmations | Retry until committed | Retriable |

- Inbox marker, business writes, saga state and outgoing commands share the transaction. Deduplicate messages and business operations by stable saga and step identity. Pending states act as semantic locks against premature actions. Conditional updates or unique reservations prevent double booking. Release the specific hold, preserving unrelated changes.
- Start with pessimistic concurrency using `SELECT ... FOR UPDATE`, with explicit creation rules and unique saga keys. A group can claim inbox markers, ensure initial rows exist, lock existing saga rows in a deterministic order, apply their transitions and bulk-write changed state. All writers need a consistent locking order covering creation and other affected tables. Retry deadlock victims as whole transactions with bounded backoff. A hot saga serializes its own work ([PostgreSQL locking](https://www.postgresql.org/docs/17/explicit-locking.html)).
- Only designated start events may create a saga. Define wait, discard or error handling for unexpected early, duplicate and late events. Keep terminal records or tombstones for the replay and redelivery horizon. Enqueue timeouts atomically with waiting states, using stage 4, and match their generation.
- Before the pivot, timeout or business failure starts compensation, in reverse order. Participants record cancellation even if a hold has yet to arrive. Confirm releases and retry failed compensations, with separate alerts for stuck compensation. After the pivot, use forward recovery and alert on stuck finalization. External calls require stable idempotency keys and reconciliation of ambiguous results. This example depends on guaranteed finalization once both holds exist.

**Stop condition.** Test success, each business failure, duplicates, concurrent starts, timeout versus late success, rollback, crash after commit before acknowledgement, and repeated or failing compensation. Use the harness and real PostgreSQL and broker tests. Measure statements, locks, memory and throughput for independent and hot sagas. Grouping savings remain a hypothesis.

### Stage 6. Request and response (M, only on request)

For short calls use HTTP or gRPC where practical. For broker migration, use a per-process reply queue, correlation ids, bounded pending calls and timeout cleanup. Validate reply destinations and ignore duplicate or late replies. Record a durable operation's result and reply in the handler transaction. Retries use a stable operation id to retrieve the result. Timeout or disconnect leaves the outcome unknown. Provide status by operation id for durable work. Volatile queues and RabbitMQ's Direct Reply-To can lose replies ([documentation](https://www.rabbitmq.com/docs/direct-reply-to)). Test timeout, reconnect, lost replies and duplicate requests.

### Stage 7. Other brokers and order for one key (L each, only on request)

- **Kafka.** Start with one in-flight group per partition. Disable automatic offset storage with Confluent.Kafka and store progress only after the PostgreSQL commit. With concurrent work, advance over the completed prefix of the records actually received for that partition. Offsets can have gaps. For offsets 10, 14 and 15, with 14 unfinished, committing 14 is safe if 10 is complete, while committing 16 would lose 14. After rollback, seek back before reading further. Pause partitions when buffers fill, keep polling within the client timeout, drain or abandon revoked work and discard stale-generation completions. A lost assignment may cause redelivery. Preserve inbox identity. A failed record may be skipped only after its durable disposition, including a persisted dead-letter obligation. Test gaps, failed groups, out-of-order completions and rebalances during commit. The [group processing example](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/guide.md#processing-deliveries-in-groups) reports 16 of 32 records lost using client defaults and 8 of 32 without seeking after failure. [Kafka consumer semantics](https://kafka.apache.org/42/javadoc/org/apache/kafka/clients/consumer/KafkaConsumer.html), [.NET client](https://docs.confluent.io/kafka-clients/dotnet/current/overview.html).
- **NATS.** Use JetStream durable pull consumers with explicit acknowledgement after commit, bounded outstanding deliveries and a tested dead-letter policy. Test redelivery after acknowledgement loss and explicit recovery of exhausted deliveries ([JetStream](https://docs.nats.io/concepts/jetstream)).
- **Order per key.** Document recipes first (Q29). RabbitMQ queue sharding with one active consumer per shard helps at the receiver, and Kafka offers partition ordering. Strict end-to-end ordering also needs stable keys and sequence numbers, publisher claims and retries preventing later messages overtaking unfinished ones across dispatchers, and serialized application of each key at the consumer. Define handling of gaps, dead letters, replay and resharding. A delayed or failed message can block its key. Test that other keys progress during the block and that a crash or rebalance cannot apply a later sequence early. [RabbitMQ queue ordering](https://www.rabbitmq.com/docs/queues).

## 7. Gates for measuring the design

### Existing decisions and prerequisites

Q30 requires the standalone proof before the host. Step 4 needs separate outage tests. Step 6 isolation has its own fault matrix and enablement rule O1. Step 7 tests migration, and Step 8 remains open. See `docs/design/2026-12-29-design-v2.md`, §§7.2, 9.1–9.3 and 10.3, and Q21–Q24, Q27 and Q30 in the adoption decisions.

- **Standalone latency (C8).** Ten interleaved full/direct pairs each at 10 and 500 events/s, one event per commit, 8 KB payload and default poll of 5 s. For each full-minus-direct mean difference, use scheduled arrival to consumer business commit. Pass when `mean + 1.833 × sample standard deviation / √10 ≤ 30 ms` in both cells. Report the 20 ms target separately. Each full run must keep commit-to-handler p99 below 100 ms and scheduled offer-to-producer-commit p99 at most 100 ms, including both halves except in the sparse cell. No drops, loss, doubled effects or growth in sparse delay or backlog between halves. Include the checkpoint pilot and 30-minute cleanup soak with expiring rows. Judge 3,000/s capacity, five events per commit, separately.
- **Memory (Q23).** Ten dedicated pairs, full minus direct allocated bytes per committed effect, summed across application processes for one consumer. The goal is a mean difference below 10,000 B. Publish each pair. Fix GC heap count and reject invalid effect counts and implausible counters. Publish retained memory separately. Allocation has its own verdict.
- **Recovery (Q27).** Test one hour of broker outage at 500 events/s and a separate ten-minute silent broker. From broker return, report both time to the last backlog business commit and time until queue depth and oldest age are normal, retries are current, no new dead letters appear and both latency limits hold for five consecutive minutes. Reconcile committed ids and effects with zero loss or doubled effects. Count manual replays. Dispatcher and consumer each need twice peak capacity.
- **Native comparison (A17, C20, C21).** Measure producer, dispatcher and consumer separately. Use the planned direct, native default, native tuned, mixed and full arms for MassTransit 8, Wolverine 6 and 7, and CAP. Match durability, work, duplicate window, cleanup and rate steps. Verify injected faults and planted loss, duplication and rollback detection. Faulty durable arms earn no speed verdict. The direct reference must show loss under a kill. Predeclare one main result. A faster claim requires all ten pairs to pass, nine wins and a median reduction of at least 5% in mean scheduled-arrival-to-business-commit latency against the tuned native arm. A worthwhile migration requires passing fault tests and both latency limits, plus at least 1.5 times the highest sustainable tuned-native rate or 30% less combined application CPU per committed message at equal, well-below-capacity rates. Report database and broker CPU alongside it. Withhold the CPU claim if their combined increase exceeds the application saving. Single-delivery Wolverine counts (C21). If the gap remains, report the missed goal for that case.

**Check the comparison before judging it.** The [Step 7 runner](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/benchmarks/Outbox.FrameworkComparison/README.md#measured-runs) uses three runs per rate step for its search. Its [p99 check](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/benchmarks/Outbox.FrameworkComparison/rules.py#L147-L155) accepts exactly 100 ms on both clocks. The standalone commit-to-handler limit is strictly below 100 ms. Keep these verdicts separate. Disclose warm-up carried into the CPU window and exclude late completions from a CPU verdict. Require a clean window for a new host comparison.

### Consumer host acceptance tests (proposed)

Confirm these proposed limits first. For Stage 1 require tests 1, 2, 4, 5 and 7 plus §8. Report test 3 separately. Test 6 applies only to Stage 5. Repeat relevant checks as features are added.

| Test | Proposed pass rule |
|---|---|
| 1. Endpoint overhead | Match SQL shape, durable work, prefetch, group cap and worker count. Require median paired committed-effect rate ≥95% of the handwritten loop and mean extra managed allocation ≤1,000 B per effect. |
| 2. Sparse traffic | At 100 offered events/s, both existing p99 limits hold in every run, with zero drops and no backlog growth. |
| 3. Single delivery | Compare at group cap 1 against tuned Wolverine. Report any shortfall under C21. |
| 4. Overload | Offer a fixed rate above measured capacity for ten minutes. Stay within agreed prefetch, worker and memory ceilings. At normal arrival rate, commit every admitted effect within a recovery deadline fixed from backlog and measured spare capacity. |
| 5. Poison messages | With a fixed seeded 1% permanent failures, median healthy committed-effect rate ≥80% of the healthy control, all expected effects present, failed messages settled by policy. |
| 6. Sagas | Across 1,000 evenly used sagas, median committed-effect rate ≥70% of the no-saga baseline. Publish single-hot-saga rate, waits and correctness. |
| 7. Disabled features | Old and new outbox-only builds meet equivalence margins for rate, latency and allocation agreed before the run, calibrated with old-versus-old controls. |

### Rules for measurement

Time and CPU decisions need quiet Linux (tuned WSL2 with retained preflight qualifies), interleaved arms and ≥5 samples, with ten pairs where decided. Publish all samples and distributions. First pass eight same-build pairs with a 95% interval within ±5 ms and detect a planted 35 ms delay within 25–45 ms. Void pairs for foreign DB activity, CPU steal ≥1%, harness error or clock uncertainty >1 ms or unknown. Normal checkpoints count. Freeze settings, windows and rules first. A missed or inconclusive gate leaves defaults unchanged. A gain may still exist. A new attempt needs a fresh predeclared rule and owner decision.

Use only dedicated disposable services. The harnesses create and drop databases and truncate the outbox schema. Exclude warm-up. Align CPU and allocation windows to admitted work through its last settlement. Report admitted/completed work, group occupancy, commits, WAL syncs, drops and recovery. Confirm the lowest PostgreSQL-read allocation sample with another. Under overload record process committed memory, GC heap before/after collections and promoted bytes, including after drain. Relate pauses to latency and pause share to throughput. Collect detailed traces separately.

## 8. Correctness that must not be traded for speed

- **Commit before success settlement.** Deduplication covers enlisted database effects while the corresponding inbox marker is retained. Broker delivery remains at least once. Size retention across services for the replay window plus the longest additional outage, queueing and redelivery delay. The library defaults are 30 days for dead letters and 32 for inbox markers. C15 uses 14 and 16 days. A two-day margin can run out. Beyond the window require business idempotency or reconciliation.
- **Bound resources.** With one consumer, eight workers and groups of 16, start with prefetch 128 per endpoint. Cap decoded message sizes and pending deliveries across reconnects. Stop intake when capacity is exhausted. Budget pooled connections for sessions, dispatcher, application work and background duplicate cleanup.
- **Shutdown.** Cancel subscription intake separately from running work. Drain by deadline. Once the handler returns successfully the processor attempts a non-cancellable commit. On expiry retire the channel and leave unfinished deliveries to return. Disable recovery intake and let running handlers release their sessions safely.
- **Observability.** Track oldest pending age, active workers, actual group size, pool waits, duplicates, fallback attempts, delayed returns, dead letters and channel replacements. Use bounded metric labels and put message IDs in diagnostic logs.
- **Release tests.** Kill or disconnect during claim, business/outbox write, commit response and individual acknowledgement. Recover and count marker, business and outgoing event rows. A precommit interruption leaves no committed work from that attempt. A committed attempt, including one whose commit response is lost, must produce only one set of durable effects. Cover in-group and concurrent duplicates, repeated outside IDs, one failing delivery, database outage, commit ambiguity, acknowledgement failure, reconnect with stale pending work, consumer timeout/cancellation, channel-only closure, shutdown and rapid repeated restarts.
- Test unavailable or unroutable dead-letter targets, queue policy conflicts, backpressure and recovery, plus mixed producer/reader versions and preserved old inbox IDs. Check that rollback, dead-letter replay and restart eventually account for every original message by its intended outcome, including deliberately quarantined messages.

## 9. What stays outside the host

Keep routing slips, job execution, a mediator, dashboards, other databases and production in-memory delivery outside this proposal. They solve different problems and each needs its own support policy. Start with explicit handler registration. Defer a general middleware pipeline and source generators until a named use case or measurement justifies them.

## 10. Decision sequence

1. **Now.** Continue the existing plan. Publish separate verdicts for standalone performance, memory, outage recovery, isolation and comparison. A pass on Npgsql alone leaves the EF Core target unproven.
2. **After condition 1.** If the receive loop is still the gap, agree on the wire and settlement contracts and the §7 limits. Prototype one pre-provisioned quorum queue with one handler. Compare it with the same handwritten loop at group sizes 1 and 16.
3. **Before exposing the host.** Pass the failure matrix in §8, including rolling upgrades. Reconcile IDs across the broker, inbox, business tables and outgoing events. If performance falls short, keep the sample and publish the result.
4. **Before expansion.** Review the evidence for conditions 2–4 and the 12-month checkpoint. Require an explicit decision for early Stage 2 work. Leave the README's service-bus boundary in place until the shipped capabilities justify a change.

## 11. Choices for the owner

These choices affect the proposed host only. The historical numbers in §4 came from different hardware and queue settings. They do not select defaults for this endpoint.

| Choice | Options and trade-offs | Recommendation |
|---|---|---|
| Packaging | Keep the sample with no new API, ship one optional package, or split the runtime from the first transport and maintain both | One optional package in this repository after proof |
| Message contracts | Local numeric IDs are compact but can collide across producers. Explicit aliases require a rollout. | Register stable aliases and deploy readers first |
| Group size | One limits repeated work. Up to 16 can share commits under load but increases the cost of a failed group. | Keep one as the starting default and offer 16 as an opt-in trial for transactional work |
| Failure isolation | Savepoints add work on every delivery. Reprocessing after rollback can repeat healthy handlers. | Retry individually only after a known message-specific rollback |
| Migration scope | Keep current adapters, add receive compatibility, or take ownership of further bus features | Keep adapters. Add Stage 2 for a demonstrated migration need. Revisit sagas only under §2. |

## 12. Evidence and limits

- [Design v2](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/design/2026-12-29-design-v2.md) records the decisions. [Adoption questions Q5–Q30](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/design/2026-12-26-adoption-questions-q5-q30.md) supply the rationale. [Step 6](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/design/2026-12-29-step-6-isolation.md) defines destination isolation and its separate test plan.
- The [Npgsql inbox repository](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs), [consumer IDs](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox/Inbox/InboxConsumerId.cs), [publish options](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox.Abstractions/Outbox/UnitOfWork/OutboxPublishOptions.cs) and [wire format builders](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox/Interop/OutboxWireFormatBuilders.cs) define the transaction and identity constraints.
- The [RabbitMQ publisher](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs#L724-L729), [metadata reader](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox.Abstractions/Outbox/Storage/OutboxMetadata.cs), [dispatcher](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs) and [storage layouts](https://github.com/tamasprincz97-dot/Outbox/blob/3dce3a3b3c95675ba201db6085455508b911e4d6/docs/storage-layouts.md) constrain routing, scheduling and replay.

This review checked the pinned source, design decisions, recorded measurements and linked documentation. The endpoint API is illustrative. No new builds, broker tests, benchmarks or migration rehearsals were performed.
