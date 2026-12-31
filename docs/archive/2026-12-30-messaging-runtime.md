> **Archived on 2026-12-30.** Second draft: the runtime with a performance focus.
> [The messaging library](../design/2026-12-30-messaging-library.md) replaces it. The text below is unchanged.

# From outbox library to messaging runtime, with a performance focus

Date: 2026-12-30. Base: `main` at `3dce3a3b`. Status: **a proposal. Nothing in it is approved, built or measured as a product.**
It is separate from the eight-step plan and changes nothing in it.

**How to read the claims**

| Mark | Meaning |
|---|---|
| [measured] | A figure from this repository that stands on its host: allocations, host-independent counts, or time/throughput from a quiet Linux host (or tuned WSL2 with kept `preflight.txt`). |
| [measured, lead] | A time, throughput or disk-dependent count from a desktop, Windows or a shared host in this repository. Ranks options; cannot decide a default or a claim. |
| [read] | Read in the code or documents of this repository at `3dce3a3b`, or on the named web page. |
| [calculated] | Arithmetic from the items above. |
| [proposed] | A suggestion of this document. Needs a decision, a test or a measurement. |

Statements about MassTransit and Wolverine internals below come from their published documentation snapshots and must be re-verified against the exact benchmarked package versions during Step 7 before publication.

## 1. The answer in short

1. **The sending half is nearly complete; the missing half is a consumer runtime** that owns queues, receives, dispatches typed handlers, settles deliveries, and recovers cleanly. `docs/guide.md` already contains a single-type RabbitMQ group loop (~100 lines) [read], but turning it into a real endpoint requires three missing pieces that the sample omits: multi-`(message_id, consumer_id)` batch inbox claiming, per-call captured outgoing-event buffering (plus optional `NpgsqlBatch` command collection), and graceful shutdown that explicitly `nack`s buffered deliveries instead of closing with unacked tags.
2. **The speed advantage must come from fewer durable commits and round trips, not from faster C#.** One PostgreSQL transaction per group of deliveries — holding the inbox markers, business writes, saga state, and outgoing outbox rows together — is the single invariant to protect in every feature. Against MassTransit's per-message consumer outbox and Wolverine's two-phase durable inbox (persist incoming envelope, then handle and mark handled), claiming markers inside the business transaction saves a full write/commit phase [read; hypothesis to verify in Step 7].
3. **Do not chase MassTransit's whole feature list.** Build a single-package RabbitMQ consumer host (Stage 1), optional MassTransit inbound compatibility and test harness (Stage 2), and — only after all four adoption conditions hold — point-to-point queue sending (Stage 3), scheduled messages in their own table (Stage 4), and batched-lock sagas (Stage 5). Leave out request/response, routing slips, a mediator, job consumers, error tables, and other databases.
4. **The start is already regulated.** Four conditions govern a full messaging library (A21, C22) [read]. None is met today. Q30 allowed a small RabbitMQ consumer host after Condition 1 ("proven") alone, though `design-v2.md` §10.4 superseded earlier texts without carrying that carve-out forward [read]. Confirming whether the carve-out still stands is Decision 1 in Section 11.

## 2. Decide first whether to do it

### Why it could make sense

- MassTransit 9 requires a commercial license; version 8 stays Apache 2.0, with official maintenance announced as ending "after 2026" ([v9 announcement](https://web.archive.org/web/2025/https:/masstransit.io/introduction/v9-announcement), read 2026-12-30). Many teams evaluate alternatives in 2027.
- Most of the hard reliability work already exists here: atomic outbox publishing, transport-neutral inbox with group claiming, outage handling, destination isolation (Step 6 design), dead letters, bulk replay, metrics, health checks, and the end-to-end benchmark harness.
- Both major free alternatives make heavier trade-offs on the PostgreSQL durable path: Wolverine's RabbitMQ transport defaults to `Inline` with publisher confirms off (`mandatory: false`), and its durable inbox uses session advisory locks for leader election (incompatible with PgBouncer transaction pooling), defaults to a 5-minute dedup window, and persists incoming envelopes before handling [read].

### Why it could be a mistake

- **Strong free alternatives exist.** Wolverine (MIT) is a mature bus with sagas, durable inbox/outbox, batching, partitioning, and MassTransit wire interop. [OpenTransit](https://opentransitlab.github.io/OpenTransit) is a community fork of MassTransit 8 for .NET 10+ planning to publish packages after v8 support ends (read 2026-12-30).
- **It reverses a written position.** `README.md` lists *"you want a service bus: sagas, handler routing"* under *When not to use it*, and the 2026-11-26 gap analysis calls sagas and handler routing *"not worth chasing"* [read].
- **The support burden changes permanently.** An outbox has one job. A consumer runtime owns queues, exchanges, wire names, settlement rules, and rolling-upgrade contracts in every user service; changing a default later breaks live clusters.
- **No Step 7 end-to-end comparison exists yet.** The MassTransit comparison harness is built (`#109`) but unrun; the Wolverine 6/7 and CAP arms are being built [read, `design-v2.md` §3]. Until Step 7 runs on Linux, nobody knows whether the advantage clears C20.
- **Single-message outbox dispatch lagged Wolverine in a November lead.** At one message per commit on a Windows workstation (512 B, broker lane), Wolverine's confirmed sender reached 630 msg/s against this library's 488 msg/s (619 vs 466 at 8 KiB) because Wolverine sends from memory after commit without reading the outbox row back [measured, lead, `Q24` / `design-v2.md` §9.3]. That ~0.5 ms gap is on the **outbox dispatch** path (not the consumer endpoint), and C21 requires reporting it honestly if it persists on Linux.

### What is already decided

From `design-v2.md` §10.4 and `adoption-questions-q5-q30.md` Q30 [read]:

| Condition | Content | State today |
|---|---|---|
| 1. Proven | Step 4 pass rule holds on the Npgsql path (soak included), the 1-hour outage test loses and doubles nothing, and memory figures are published | Not measured; the full benchmark runs after Steps 5.7, 6 and 7 are built |
| 2. Used | Two applications in production for three months, at least one outside the owner's projects | Not known to be met |
| 3. Asked for | Three users with a concrete need that the MassTransit/Wolverine adapters cannot meet | Not known to be met |
| 4. Affordable | A second maintainer or a fixed weekly time budget, and no open correctness defect | Open |

- Q30 allowed a small RabbitMQ consumer host after Condition 1 alone (connection, prefetch, inbox, ack after commit, limited retries, clean stop; **no sagas and no routing rules**), with a 12-month review clock for Conditions 2 and 3. `design-v2.md` §10.4 lists only the four conditions without repeating that carve-out, so Decision 1 reconfirms it.
- The owner's own need can replace Conditions 2 and 3, never Condition 1. In C22 the owner had no such need.

### The recommendation

Keep all four conditions. Finish Steps 5.7, 6, 7 and the measured Linux session first. Only if Condition 1 passes **and** Step 7 clears C20, build Stage 1 as a **separate package above the existing ones** (`Princz.Messaging.RabbitMq`). The outbox and inbox stay usable standalone beside MassTransit or Wolverine; the core packages never reference the messaging packages.

| Option | Advantage | Disadvantage |
|---|---|---|
| A. Stay an outbox and inbox library | Clear product story; no bus support burden | Users still need MassTransit, OpenTransit or Wolverine alongside it |
| **B. One RabbitMQ consumer host after Condition 1 + C20; more only under all four conditions** (recommended) | Reuses existing inbox/outbox; stopping after Stage 1 wastes nothing | Two product stories to maintain |
| C. Full MassTransit replacement started now | Broadest feature parity | Years of parity work before proving the core speed thesis |

## 3. What exists and what is missing

MassTransit capabilities follow its [feature map](https://masstransit.massient.com) (read 2026-12-30). "Here today" was verified on `main` at `3dce3a3b`.

| Area | MassTransit | Here today (`3dce3a3b`) | Gap |
|---|---|---|---|
| Publish an event | Yes | `IOutbox` (`For(db).Stage`, `For(conn, tx).InsertAsync`, `For(batch).ExecuteAndInsertAsync`) | None |
| Outbox and inbox | Yes | Yes: outage handling, dead letters, bulk replay, separate retry lane, lock-wait timeout | Multi-`(message_id, consumer_id)` batch claim for mixed-handler endpoints (**Stage 1**) |
| Receive endpoint (queue, prefetch, workers, settlement, reconnect) | Yes | Single-type sample loop in `docs/guide.md` | **Large — Stage 1** |
| Handler dispatch by message type | Yes | No | **Stage 1** |
| Groups of deliveries | Batch consumers | `InboxProcessor.ProcessBatchAsync` (single `consumerId` per group) | Multi-`consumerId` batch claim + endpoint worker (**Stage 1**) |
| Events published from inside a handler | Consumer outbox | `outbox.For(session)`, `outbox.For(session, batch)`, `outbox.For(db).Stage` | Per-call capture buffer (`context.Publish`) + internal multi-options `unnest` flush, because `InsertManyAsync` takes no per-message options and `OutboxConsumedMessage` is one ambient `AsyncLocal` gated on `IsMassTransit` (**Stage 1**) |
| Topology (exchanges, queues, bindings) | Automatic | `RabbitMqMassTransitTopology.DeclareAsync` (MassTransit fanout exchanges + inheritance bindings only) | Native exchanges, quorum queues, DLX, queue bindings, and `ExternallyOwned` mode (**Stage 1**) |
| Immediate & delayed retry of a handler | `UseMessageRetry` + delayed/scheduled redelivery | None in library; guide uses RabbitMQ 4.3+ quorum `x-delivery-limit` + `x-delayed-retry-*` | Queue policy/args + optional short in-process transient retry (**Stage 1**) |
| Test harness | `ITestHarness` | Internal test helpers only | Public `Princz.Outbox.Testing` (useful without a bus) + endpoint harness (**Stage 2**) |
| Receive MassTransit producers | Native | Outbound `OutboxWireFormats` only | Inbound MassTransit envelope reader + `ExternallyOwned` queue mode (**Stage 2**) |
| Send a command to one queue | `ISendEndpoint` | Fixed per type (`OutboxWireFormats.SendToQueue`); row holds no destination | Per-row destination in `metadata` v3 + Step 6 pause-key update (**Stage 3**) |
| Scheduled messages | Quartz / Hangfire / broker | Per type only on AMQP 1.0 + RabbitMQ 4.4+ quorum queues, non-cancellable, counted from publish | Dedicated `scheduled_messages` table promoted to outbox when due (**Stage 4**) |
| Sagas | State machines, multiple stores | No | PostgreSQL batched-lock `jsonb` sagas (**Stage 5**) |
| Middleware | Large filter pipeline | No | Built-in logging + OTel; at most one optional wrapper delegate (**Stage 1**) |
| Request/response, routing slips, job consumers, mediator, dashboard | Yes | No | **Leave out** (Section 9) |
| Order for one key | In-process partitioner | Not promised (C14) | Only on real user need (Q29); separate design |
| Brokers | RabbitMQ, ASB, SQS, ActiveMQ, SQL, Kafka, Event Hubs | RabbitMQ (0.9.1 & AMQP 1.0), Kafka (Confluent & Dekaf), NATS | RabbitMQ consumer first; other consumer transports only on request |
| Databases | Several | PostgreSQL | Keep PostgreSQL-only; the SQL primitives depend on it |

## 4. Where the time goes, and what follows from it

### The numbers

**Consumers (burst drain)**, 8 KiB JSON, one Windows workstation, `ConcurrentBatches = 4`, medians of 5 rounds, one business insert per message [measured, lead, `docs/guide.md`, `e2e-matrix-results-2026-12-04.md`]:

| Setup | RabbitMQ (0.9.1) | Kafka (Confluent) | NATS JetStream |
|---|---:|---:|---:|
| 1 consumer, 1 delivery/tx | 531/s | 413/s | 430/s |
| 8 consumers, 1 delivery/tx | 2,671/s | 1,974/s | 2,179/s |
| 16 consumers, 1 delivery/tx | 3,970/s | 2,913/s | 3,403/s |
| 8 consumers, groups up to 16 | 7,554/s | 6,821/s | 4,773/s |

- A worker's transaction took ~2.0 ms/msg alone and ~0.49 ms/msg in groups of 16 [measured, lead, same Windows workstation]. Those groups sent one SQL insert per delivery rather than one batched `unnest` statement.
- At a paced 3,000 events/s on tuned WSL2 (`fdatasync` 634 µs via `pg_test_fsync`), the limit was WAL sync time (0.71 to 0.91 of loaded time), not CPU [measured, `quiet-session-wsl-2026-12-07.md`].
- Publishing through `MassTransitOutboxPublisher` (deserializing and re-serializing via `IBus`) allocated **27.5 KB/msg** [measured] at 2,811 msg/s [measured, lead], versus **3.5 KB/msg** [measured] at 7,408 msg/s [measured, lead] for `RabbitMqOutboxPublisher` sending stored bytes (512 B, batch 100, workstation) [read, `README.md`]. This compares two publishers of this library, not the two products end-to-end.

### What follows

With Npgsql pipelining `BEGIN` into the first command, one delivery alone with batched business + outbox SQL costs **3 round trips and 1 durable commit** (`BEGIN`+claim, business+outbox batch, `COMMIT`). A full group of 16 using `IGroupHandler<T>`, EF Core batching, or write-only `IMessageHandler<T>` handlers that append SQL to `context.Batch` and buffer events via `context.Publish` costs the same **3 round trips and 1 durable commit** — 16× fewer per message [calculated]. By contrast, a naive per-message handler executing 1 business query and 1 immediate `outbox.For(session).InsertAsync` per message costs **34 round trips** for a group of 16 [calculated], erasing half the gain.

**Groups fill only under backlog, and fill size depends on disk speed.** At a paced 3,000 events/s on WSL2 (group cap 4), the mean group was ~2.1 deliveries with synchronous commit and ~1.45 without sync cost [measured, disk-dependent, `quiet-session-wsl-2026-12-07.md`]. Groups absorb bursts and protect against falling behind; they do **not** divide steady-state WAL load by 16 on an unloaded disk, and no documentation may claim otherwise.

### Seven rules for every feature

1. **At most one durable commit per group.** Inbox markers, business writes, saga state, and outgoing outbox events commit together.
2. **No extra round trip on the normal path.** Statements travel in the same `NpgsqlBatch` or use `unnest`. Per-message handlers buffer outgoing events and flush them once per group.
3. **Never wait to fill a group.** Drain what is already queued, up to `MaxGroupSize`. Zero artificial batching delay keeps low-rate p99 flat.
4. **Resolve everything at startup.** Handlers, wire names, serializers (`JsonTypeInfo<T>` where source-generated), and `consumerId`s go into `FrozenDictionary` tables once. Zero reflection, zero closure capture, and zero boxing per message.
5. **Do not serialize twice, and avoid mid-life GC promotion.** Outbox sends stored bytes verbatim; the consumer runtime avoids copying payloads into Gen1/Gen2-surviving arrays (`ArrayPool<byte>` or decode-in-worker with tight prefetch, clearing per-worker list references after every group).
6. **Bound every resource.** Prefetch, worker count, group size, connection pool budget, lock-wait timeout, and channel-level in-flight counts are all bounded. No unbounded internal queue without broker prefetch behind it.
7. **A switched-off feature costs zero**, proven by allocation tests and paired runs.

## 5. The target shape

```mermaid
flowchart LR
    subgraph New["New packages (proposed)"]
        E["RabbitMQ receive endpoint (dedicated conn, prefetch, workers, per-delivery channel)"] --> H["Typed and group handlers (context.Batch + captured Publish)"]
        S["Sagas (Stage 5, batched FOR UPDATE)"] --> H
    end
    subgraph Present["Present packages (unchanged core)"]
        I["Inbox session (multi-pair batch claim, one transaction)"]
        O["Outbox writer (one batched insert)"]
        D["Dispatcher (dedicated publisher conn)"]
    end
    B{{"RabbitMQ quorum queues"}} --> E
    H --> I
    H --> O
    I --- DB[("PostgreSQL")]
    O --- DB
    DB --> D --> B
```

### What one group does

1. **Receive & stage:** The RabbitMQ callback validates the message id (`Guid.Empty` or missing -> `BasicRejectAsync(requeue: false)`), checks `content-type` / `content-encoding`, resolves the wire `type` name in a `FrozenDictionary`, copies the payload into a pooled `IMemoryOwner<byte>` slice (avoiding single-threaded JSON decoding on the AMQP receive loop and avoiding per-message `byte[]` heap allocations; benchmarked against callback-thread decode in Gate 1), and pushes a value-type `Delivery` holding its own **`IChannel` reference** and `x-delivery-count` into `Channel<Delivery>`.
2. **Pull a group without waiting:** A worker wakes on `WaitToReadAsync`, drains up to `MaxGroupSize` already-buffered deliveries into a reused `List<Delivery>`, and decodes them (returning pooled byte buffers immediately in `finally`, so decoded object graphs stay short-lived in Gen0). **Deliveries with `x-delivery-count > 0` always run alone (group size 1)** so previously failed poison messages never contaminate healthy groups, while healthy messages returned by a DB-outage or shutdown `nack` (`Redelivered == true`, `x-delivery-count == 0`) still run in full groups during recovery.
3. **One scope, one transaction, one multi-pair claim:** Open one DI scope for the group (so EF Core handlers share one `DbContext` and transaction; handlers and scoped services must not hold mutable per-message state across invocations), begin a transaction, and claim all `(message_id, consumer_id)` pairs in **one statement**, sorted by `(message_id, consumer_id)` to prevent deadlocks across concurrent groups.
4. **Run handlers for claimed deliveries:** Skip duplicates (both previously committed and repeated within the same group). Write-only Npgsql handlers can append commands to `context.Batch` (caveat: results cannot be read mid-handler, and constraint errors surface at flush before 1-by-1 fallback; read-then-write hot paths use `IGroupHandler<T>`), or use EF Core tracked entities. `context.Publish(msg, options)` **captures** serialized bytes, `Activity.Current`, and that delivery's `conversationId`, `initiatorId`, and safe headers at call time (Rule A8) into a pooled group write buffer — not via `TransactionOutbox.InsertManyAsync`, which accepts no per-message options and reads a single `IsMassTransit`-gated `AsyncLocal` [read, `NpgsqlOutboxWriter.cs`, `OutboxConsumedMessage.cs`].
5. **Flush once, commit once:** Append the captured outbox `unnest` insert to `context.Batch` (or run it alone if `context.Batch` is empty; EF Core flushes via its single `SaveChangesAsync`), commit once with `CancellationToken.None`, and wake the outbox dispatcher.
6. **Settle on each delivery's channel:** Call `delivery.Channel.BasicAckAsync(delivery.Tag, multiple: false)`. Under `RabbitMQ.Client` 7.3.1 automatic recovery, `AutorecoveringChannel` shifts tags via `ActiveDeliveryTagOffset` and silently ignores pre-recovery acks [read, `RabbitMQ.Client.dll`]; holding the `IChannel` object per delivery additionally guarantees a manually reopened channel never receives tags from a closed predecessor. On failure (`AlreadyClosedException`), log and continue — the broker redelivers and committed inbox markers drop duplicates. Clear the reused group list so no references survive into Gen1/Gen2.

### Failure handling inside a group

| Failure kind | Action | Why |
|---|---|---|
| Missing/empty `message-id`, invalid JSON/encoding | `BasicRejectAsync(requeue: false)` before DB work | Poison on arrival; never enters a transaction or retries |
| Unknown wire `type` | `BasicNackAsync(requeue: true)` with `x-delayed-retry-type: all` until `x-acquired-count` exceeds `UnknownTypeMaxAcquisitions`, then `BasicRejectAsync(requeue: false)` (Decision 5) | Rejecting under `x-delivery-limit` (5 × 1 s linear) dead-letters in ~15 s — shorter than most rolling deploys; nacking avoids burning `x-delivery-limit` while bounding permanently unknown types by acquisition count |
| Database away (`DatabaseAway`: socket/IO or SQLSTATE `57P01`/`57P02`/`57P03`) | Wait 1 s, then `BasicNackAsync(requeue: true)` for the whole group (never split one-by-one) | On RabbitMQ 4.3+ quorum queues, `nack` does not consume `x-delivery-limit` |
| Handler or SQL error in a group of >1 | Roll back transaction and reprocess deliveries one at a time (each in its own transaction). If DB goes away mid-fallback, `nack` the remaining ones without trying. | Zero savepoint cost on the happy path; isolates the one failing message. Combined with running `x-delivery-count > 0` deliveries alone, cuts 1%-poison group failure from ~61% to ~15% [calculated] |
| Single delivery failure | `BasicRejectAsync(requeue: true)` | Counts against quorum queue `x-delivery-limit`, then routes to DLX |
| Shutdown (`CancellationToken` canceled) | Call `BasicCancelAsync`, finish running groups, **explicitly `BasicNackAsync(requeue: true)` every remaining buffered delivery** (within a bounded grace timeout), then close | Leaving buffered deliveries unsettled until channel close increments `x-delivery-count` on RabbitMQ 4.3+ quorum queues (tested on 4.4.2: 4 stops dead-lettered healthy messages at limit 3). `docs/guide.md`'s sample has the same flaw and must be updated. |

### Packages [proposed]

Start lean — **no speculative abstraction package before a second consumer broker exists:**

| Package | When | Content |
|---|---|---|
| `Princz.Messaging.RabbitMq` | Stage 1 | Endpoint options, handler registration, group worker, per-delivery channel settlement & shutdown nack drain, quorum topology helper, logging/OTel, metrics. (Multi-pair batch claim and internal per-message-options batch outbox insert live in `Princz.Outbox.Abstractions` / `Persistence.Npgsql` / `Persistence.EFCore`.) |
| `Princz.Outbox.Testing` + `Princz.Messaging.RabbitMq.Testing` | Stage 2 | Public in-memory outbox store + recording publisher + `DrainAsync` (useful even without a bus, G15), plus in-memory endpoint test driver |
| `Princz.Messaging.Sagas` | Stage 5 (all 4 conditions) | Batched-lock PostgreSQL `jsonb` saga store and handler wiring |

Do **not** create a separate transport-agnostic `Princz.Messaging` package or `IMessageTransport` interface in Stage 1. RabbitMQ settles per delivery tag; Kafka tracks monotonic partition offsets. Extract shared abstractions only if a second consumer broker is actually requested.

### How it could look [proposed, does not exist]

```csharp
// Shared wire contract (reuses OutboxWireFormats so producer and consumer agree on the wire name)
builder.Services.AddRabbitMqMessaging(m => m
    .Connection(sp => ...)                // separate IConnection from the outbox publisher
    .Endpoint("shipping", e =>
    {
        e.MaxGroupSize = 1;               // default 1 (safe with side effects); opt into 4-16 for high-rate DB handlers
        e.Workers = 8;
        e.PrefetchCount = 16;             // default: 2 x Workers x MaxGroupSize (e.g., 256 for 8 x 16)
        e.LockWaitTimeout = TimeSpan.FromSeconds(2);
        e.Handle<OrderPlaced, ShipOrder>("ship-order"); // required stable inbox marker name
    }));

public sealed class ShipOrder : IMessageHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced message, MessageContext context, CancellationToken ct)
    {
        // Business writes use context.Session (Npgsql) or scoped DbContext (EF Core); never commit here.
        // Outgoing events are buffered on context and flushed in one batch before the group's single commit,
        // automatically preserving conversationId, initiatorId, and safe headers from this delivery.
        context.Publish(new OrderShipped(message.OrderId));
        return ValueTask.CompletedTask;
    }
}
```

A second interface, `IGroupHandler<T>`, receives `ReadOnlySpan<GroupMessage<T>>` (or `IReadOnlyList<GroupMessage<T>>`) so hot-path Npgsql handlers can issue a single `unnest` statement per group (3 RTTs per group of 16 instead of 19). `IMessageHandler<T>` is the default; EF Core's `SaveChangesAsync` already batches multiple tracked inserts into one round trip at commit time.

**The hard trade-off of groups: one failing delivery aborts the PostgreSQL transaction.**

| Choice | Happy-path cost | Failure effect |
|---|---|---|
| **Roll back and replay one at a time** (recommended) | Zero extra SQL statements | Healthy handlers in the failed group execute a second time; external side effects (email, HTTP) must be idempotent or use `MaxGroupSize = 1` |
| Savepoint per delivery | 2 extra SQL commands (`SAVEPOINT`/`RELEASE`) per delivery on every group | Only the failing delivery rolls back |

Keep `MaxGroupSize = 1` as the default (matching `docs/guide.md` today) so handlers with external side effects are safe by default, and document opting into `MaxGroupSize = 4..16` for high-throughput database-only endpoints. If Gate 6 shows 1-at-a-time fallback hurts throughput under realistic poison rates, evaluate binary-split (bisection) fallback before adding savepoints.

## 6. The stages

Relative sizes (S, M, L) are rough scope indicators, not day estimates. Each stage has a stop gate (Section 7).

### Stage 0: prove the outbox and run the comparison (no new messaging work)

Finish Steps 5.7 (per-service schema), 6 (destination isolation), 7 (MassTransit, Wolverine 6/7, CAP comparisons), and the Step 4 Linux session. Stop here if Condition 1 fails or Step 7 misses C20.

### Stage 1: RabbitMQ receive endpoint (L), after Condition 1 + C20

- **Prerequisites in existing packages:**
  - Add multi-`(message_id, consumer_id)` batch claiming to `IInboxRepository`, `NpgsqlInboxRepository`, `EFCoreInboxRepository`, and `InboxProcessor` (`INSERT INTO <schema>.inbox_messages (message_id, consumer_id) SELECT * FROM unnest($1::uuid[], $2::integer[]) ORDER BY 1, 2 ON CONFLICT DO NOTHING RETURNING message_id, consumer_id`). Respect the Step 5.7 schema setting.
  - Add an internal batch-write entry point on `NpgsqlOutboxWriter` (and EF Core staging) that accepts per-message captured metadata (`conversationId`, `initiatorId`, `headers`, `traceparent`) and can append its `unnest` insert to a shared `NpgsqlBatch` (`context.Batch`), bypassing the single-`AsyncLocal` `IsMassTransit`-gated `OutboxConsumedMessage` path.
- **Endpoint runtime (`Princz.Messaging.RabbitMq`):**
  - Dedicated consumer `IConnection` (never shared with `RabbitMqOutboxPublisher`, so publisher flow control or memory alarms never block consumer acks).
  - Group worker with per-delivery `IChannel` reference (relying on `RabbitMQ.Client` 7.3.1's `ActiveDeliveryTagOffset` across auto-recovery and per-delivery channel identity across manual reopens), `BasicCancelAsync` + explicit `BasicNackAsync` of buffered deliveries on shutdown, solo execution for `x-delivery-count > 0` deliveries, configurable `LockWaitTimeout`, `context.Batch`, and per-call captured `context.Publish(...)`.
  - Built-in structured logging (`[LoggerMessage]`), OpenTelemetry `Activity` linking/propagation (`traceparent`), and Prometheus metrics (processed, duplicates, dead-lettered, group size, handler duration, age at handler via `sentTime` for non-UUIDv7 IDs). One optional `IMessageMiddleware` delegate resolved at startup (zero cost when unset).
- **RabbitMQ 4.3+ quorum queues and settlement:**
  - Require **RabbitMQ 4.3+** for native delayed retry (`x-delayed-retry-type: all`, short `x-delayed-retry-min` such as 1 s so shutdown nacks redeliver promptly, and `x-delayed-retry-max`) and non-counting `basic.nack` during DB outages, shutdowns, and rolling-deploy unknown types. Document clearly that RabbitMQ 4.0–4.2 counts `nack` against `x-delivery-limit` and has no built-in delayed retry.
  - Declare quorum queues with `x-delivery-limit`, `x-dead-letter-exchange`, `x-dead-letter-strategy: at-least-once`, **and `x-overflow: reject-publish`** (required by RabbitMQ even without `x-max-length`, or `at-least-once` silently falls back to `at-most-once` [read, RabbitMQ docs]), or `ExternallyOwned` / passive mode when an operator or MassTransit already owns the queue, preventing `406 PRECONDITION_FAILED`. Bindings are additive only; removing a binding is manual.
  - Repair the shutdown rule in `docs/guide.md`'s `OrderPlacedGroups` sample alongside Stage 1 so standalone guide users do not dead-letter buffered messages across restarts.
  - Validate that max redelivery horizon (`x-delivery-limit × x-delayed-retry-max`) fits inside `InboxRetentionDuration - ReplayWindow` (default 2 days; W20 max 24 h).
  - **No error database table.** Record failure details in structured logs and OTel exception events; dead-lettered payloads go atomically to the queue's DLX.
- **Stable wire names:** Today `RabbitMqOutboxPublisher` sends `MessageTypeHelper`'s integer id as AMQP `type` when no `OutboxWireFormats` entry exists [read, `RabbitMqOutboxPublisher.cs`, `OutboxWireText.cs`]. Extend `OutboxWireFormats` with a native format carrying an explicit stable text name (required at registration; never derived from a C# class name) and matching fanout exchange, so producers and consumers share one wire contract. Keep the integer `type_id` in PostgreSQL.
- **Content-type and encoding validation:** Verify `content-type` and `content-encoding` before deserialization; reject unsupported formats/encodings without requeueing instead of silently mis-decoding bytes.
- **Stop condition:** Gates 1, 2, 3, 4, 5, 6 and 8 (Section 7), plus crash and rolling-deploy tests (Section 8).

### Stage 2: test harness and MassTransit inbound compatibility (M)

*Note: Q30 authorized only Stage 1 after Condition 1. Running Stage 2 before Conditions 2–4 requires an explicit owner decision (Decision 6).*

- **Public test harness:** `Princz.Outbox.Testing` (in-memory store, fault-injecting publisher, `DrainAsync` — valuable for standalone outbox users too) plus an in-memory driver for `Princz.Messaging.RabbitMq` handlers so application tests run without Docker.
- **Receive MassTransit producers:** Inbound reader for `application/vnd.masstransit+json` envelopes (matching `messageType[]` URNs, reading `MT-OriginalMessageId` then envelope `messageId`, passing envelope `sentTime` to `InboxProcessor` because MassTransit uses `NewId` rather than UUIDv7, and supporting `ExternallyOwned` queues so existing MassTransit queues do not fail with `406 PRECONDITION_FAILED`). Enables one-service-at-a-time migration without a big-bang cutover.
- **Stop here.** Everything below waits for all four conditions (A21, C22), and scheduling/ordering additionally require a real application asking for them (Q29).

### Stage 3: send a command to one queue (M), after all four conditions

Today the message type fixes the destination; the row holds none [read, `docs/switch-from-masstransit.md`].

- **Metadata v3:** Store an optional destination queue name in `metadata` and bump `OutboxMetadata.Version` from 2 to **3** so older dispatchers leave v3 rows waiting instead of publishing them to the type's default exchange (`OutboxMetadata.cs`). Update `OutboxMetadata.Difference` to compare the destination (fulfilling B4).
- **Registered destinations only:** Only queue names declared at startup are accepted (blocks arbitrary data-driven routing and bounds Step 6 metric/pause-map cardinality).
- **Mandatory routing:** Point-to-point queue sends must always publish with `mandatory: true` (never `AllowNoSubscribers`, matching `MessageTypeHelper.RefuseNoSubscribersToAQueue`), so a mistyped or missing queue returns `basic.return` -> `Failed`.
- **Step 6 integration:** Key Step 6 destination pauses by effective destination (`row metadata destination ?? type default destination`) rather than `typeId` alone.

### Stage 4: scheduled messages (M), after all four conditions + real need (Q29)

**Do not reuse `outbox_messages.next_retry_at` for business-scheduled messages.** Inspecting `3dce3a3b` reveals five concrete collisions if long-horizon scheduled rows live in the outbox table:

1. **Deferral sentinel collision:** `OutboxDispatcher.cs` treats `Due` lane rows with `retry_count = 0` as "only ever deferred", so `Unavailable` and `NoDestination` defer them forever instead of charging attempts [read, `OutboxDispatcher.cs:259-261`].
2. **Age metrics and health checks:** `OldestPending` (`OutboxStorageLayout.cs:238`) and `InboxProcessor` (`InboxProcessor.cs:342`) compute age from `message_time(id)`. A 60-day reminder spikes `outbox.oldest_pending_age` to 60 days on arrival and trips Kubernetes health checks.
3. **`ReplayWindow` expiry:** A message scheduled past `ReplayWindow` (default 30 days) is born un-replayable if it dead-letters on delivery day.
4. **Pinned partitions:** A far-future row in an old id-range partition keeps that partition alive until the reminder fires [read, `docs/storage-layouts.md`].
5. **Step 6 early-claim starvation:** Step 6's sweep and probe queries walk `IX_outbox_messages_due` capped at 100,000 rows [read, `step-6-isolation.md` §7]; a backlog of future scheduled reminders crowds out paused-destination sweeps and competes with real retries in one lane.

**Proposed design:** A dedicated `<schema>.scheduled_messages` table (opt-in; zero cost when disabled, Rule 7), written in the caller's transaction alongside business data and indexed on `(deliver_at, id)`. A small promoter loop wakes every `SchedulePollInterval` (default 1 s) and promotes due batches of up to 500–1,000 rows in **one atomic CTE** (`WITH due AS (DELETE FROM scheduled_messages WHERE deliver_at <= statement_timestamp() ... FOR UPDATE SKIP LOCKED RETURNING ...) INSERT INTO outbox_messages ...`) with **fresh UUIDv7 ids** and wakes the fresh outbox lane.

- Cancellation is a single `DELETE FROM scheduled_messages WHERE id = $1` before promotion (still document that receivers must tolerate a reminder that fired before cancel ran).
- Fresh UUIDv7 ids at promotion keep `OldestPending`, health checks, `ReplayWindow`, partitioning, Step 6 isolation, and `InboxMessageAgeAtHandler` 100% untouched.
- Measure a thundering herd of 100,000 reminders due at 09:00 to confirm promotion does not starve normal outbox traffic.

### Stage 5: sagas (L), after all four conditions

A saga persists workflow state across correlated messages inside the **same PostgreSQL transaction** as the inbox markers and outgoing events, avoiding the extra round trips and optimistic-concurrency retry storms of generic saga repositories.

**Batched execution model (one transaction per group):**

1. Claim all `(message_id, consumer_id)` inbox markers (1 RTT).
2. Extract saga correlation keys for the claimed messages, sort keys deterministically (deadlock-free), and classify each message as `Start`/`StartOrHandle` (may create) vs `Handle` (existing only).
3. In **one `NpgsqlBatch` (1 RTT)**: insert missing rows ONLY for keys triggered by a `Start`/`StartOrHandle` message (`INSERT ... ON CONFLICT DO NOTHING`), then lock and read all referenced keys (`SELECT ... WHERE id = ANY($1) ORDER BY id FOR UPDATE`). **Never auto-insert for `Handle`-only messages**, or late timeouts and stale replies resurrect ghost sagas.
4. Apply messages in memory in delivery order; multiple messages for one saga in the same group fold into one state update. For a `Handle`-only message:
   - **Soft-completed row exists (`completed_at IS NOT NULL`):** terminal saga — ignore and acknowledge (unless the handler explicitly handles post-completion events).
   - **No row exists at all:** **do not ignore by default** — under PostgreSQL `READ COMMITTED`, a reply (such as `PaymentReceived`) arriving while the `OrderPlaced` transaction is still uncommitted sees zero rows, so acknowledging it would silently lose the event. Retry (redeliver with delay) and then dead-letter, unless a specific message type (such as a post-retention timeout) explicitly opts into `IgnoreIfMissing` or is registered as `StartOrHandle`.
5. In **one `NpgsqlBatch` (1 RTT)**: write all modified saga rows via `UPDATE ... FROM unnest($1::uuid[], $2::jsonb[], ...)` together with all buffered outgoing outbox events (and any scheduled timeout inserts into `scheduled_messages`).
6. Commit once (1 RTT).

- **Total cost:** **4 round trips** (+1 RTT per group, not per message) and **still 1 durable commit** [calculated].
- **Lock-ordering invariant:** Always acquire locks in the order `inbox_messages -> saga_table -> business_tables`. Keep external I/O out of saga handlers; one hot saga serializes on its row lock.
- **Storage (one choice in v1):** One table per saga type inside the service's configured schema (Step 5.7), storing state in a `jsonb` column with explicit `status` and `completed_at` columns. **Soft-complete terminal sagas** (`completed_at IS NOT NULL`) and purge them on a retention window at least as long as `InboxRetentionDuration` / max timeout, rather than immediate `DELETE`, so late deliveries and timeouts see a terminal state instead of creating ghost rows.
- **API:** Plain handler methods on the state class (`Start`, `StartOrHandle`, `Handle`, `NotFound`) with an enum status field — no state-machine DSL in v1.
- **Distributed-saga contract (documented prominently):** Sagas have **no ACID isolation across services**. Every saga design must model compensatable / pivot / retriable steps, semantic locks (`*_PENDING` states), atomic check-and-act inside participants, idempotent compensations (retried until success, with compensation dead letters alerted separately), timeouts per waiting state (requires Stage 4), and out-of-order arrivals (e.g., `PaymentReceived` before `OrderPlaced`).

## 7. Gates: how to prove the performance focus

Every stage must pass its pre-written gates before the next starts. All time/throughput gates run on a **quiet Linux host** (or the tuned WSL2 distro with `preflight.txt` kept), with **interleaved A/B arms**, **`pg_test_fsync` reported beside every figure**, and the **voiding rules of `design-v2.md` §9.1** (foreign DB activity, CPU steal >= 1%, harness error; checkpoints never void a run; all attempted pairs published). Allocation gates fix GC heap count and validate the counter against a known payload check (B6, A16).

| Gate | Compare | Workload | Pass rule (written before the run) [proposed, except C20/C21] |
|---|---|---|---|
| 1. Runtime overhead | Stage 1 endpoint vs handwritten `docs/guide.md` loop (same group cap, same `unnest` write) | 10 interleaved pairs (swapped order every 2nd pair), 8 KiB JSON, burst + steady 500/s | 95% bound of throughput loss <= 5%; 95% bound of extra p99 <= 5 ms; allocated bytes/msg delta <= 1,024 B (fixed GC heaps, validated counter); GC pause time < 5% and 0 Gen2 leak |
| 2. Worth migrating (C20) | Outbox + endpoint vs tuned MassTransit 8 and Wolverine 6/7 (all with durable outbox + inbox) | Step 7 protocol (`design-v2.md` §9.3), 10 interleaved pairs, 8 KiB JSON, 3-node RabbitMQ quorum queues | All fault tests pass; both 100 ms p99 limits hold; ahead in >= 9/10 pairs with >= 5% median gain ("faster"), AND >= 1.5× max steady rate or >= 30% lower combined app CPU/msg (PG + broker CPU published beside it) |
| 3. Single message at a time (C21) | End-to-end (producer + dispatcher + endpoint, 1 msg/tx, `MaxGroupSize = 1`) vs tuned Wolverine | 10 interleaved pairs at 512 B and 8 KiB | 95% bound of throughput gap <= 5% (within noise) or faster. If slower, the report explicitly records C21 missed for this case — no rule changes after the run |
| 4. Low-rate latency | Stage 1 endpoint in Step 4 sparse & steady cells | 10 interleaved pairs at 10/s and 500/s (1 event/tx, 8 KiB, Step 4 profile C16) | Mean delta upper 95% bound <= 30 ms (C8); every full run p99 < 100 ms commit-to-handler and <= 100 ms offer-to-commit; 0 lost, 0 doubled |
| 5. Overload & recovery | Offer > max sustainable rate for 10 min, then stop offers and drain | 3-node RabbitMQ quorum queues, durable commits | GC heap size **After** compacting gen2 GC stays bounded (no monotonic Gen2 promoted-bytes growth); private committed bytes bounded; recovery measured to **last consumer business commit** + 5 consecutive normal minutes (<100 ms p99, Q27); 0 lost, 0 doubled |
| 6. Poison isolation | 1% permanent-failure messages among healthy traffic, `x-delivery-limit = 5` | Both `MaxGroupSize = 1` and `MaxGroupSize = 16`, steady paced load (e.g., 500/s and 2,000/s) AND burst | Healthy messages keep >= 80% of steady rate at `MaxGroupSize = 1` and remain within 100 ms p99. For `MaxGroupSize = 16`: running `x-delivery-count > 0` deliveries alone cuts full-group fallback probability from ~61% to `1 - 0.99^16 ≈ 14.9%` [calculated]; healthy traffic keeps >= 80% of steady rate and actual burst retention is measured and published |
| 7. Sagas | 1,000 even saga keys, then 1 hot saga key, with concurrent overlapping groups | 10 interleaved pairs vs non-saga endpoint | Even keys: >= 70% of non-saga rate, **0 deadlocks**, **0 concurrency-conflict retries**. Hot key: published as characterization, not gated |
| 8. Switched off costs nothing | Outbox alone before vs after new packages (isolation/consumer unused) | 10 interleaved pairs + `OutboxDispatcherAllocationTests` | 95% bound within Step 6 O1 noise limits (<= 3% rate, <= 5 ms p99); **0 extra bytes/msg** allocated |

**Rules for measuring (from project history):**

- Align with Step 4 / C16 reference profile: 8 KiB JSON, 10/s and 500/s × 1 event/tx, 3,000/s × 5 events/tx, Linux, 3-node RabbitMQ quorum queues, durable commits, `pg_test_fsync` reported.
- Tune every competitor (prefetch, concurrency, batch size, outbox poll/delay, confirms) and publish exact configurations before the run (B7).
- Report round trips, WAL syncs, and write transactions (`writeTransactions`, excluding Npgsql session resets) beside latencies.
- Never alter thresholds, add rounds, or explain away a failed round after seeing results. A missed gate leaves the default unchanged; any re-test requires a new rule written beforehand.

## 8. Correctness that must not be traded for speed

- **Acknowledge only after the commit**, using each delivery's own `IChannel` reference (never a shared mutable channel field across manual reopens).
- **Separate broker connections for publishing and consuming.** Publisher flow control or broker alarms must never block consumer acknowledgements.
- **At-least-once dead lettering requires `x-overflow: reject-publish`** on the source quorum queue, even with no `x-max-length` set.
- **Marker names are permanent and scoped per handler.** Require an explicit string name at registration (never default to C# class name); reject collisions at startup.
- **Multi-service schema isolation (W11, W12, Step 5.7):** Every table (inbox, scheduled messages, saga state) lives in the service's configured schema; two services never share an inbox table.
- **Retention safety margin (W9, W20):** `InboxRetentionDuration` (and completed-saga retention in Stage 5) must exceed `ReplayWindow` plus the maximum broker delayed-retry window, longest saga timeout, and outage horizon.
- **At-least-once stays the promise.** Never claim "exactly once". Handlers with external side effects default to `MaxGroupSize = 1` and require their own idempotency keys.
- **External / non-UUIDv7 message IDs:** Reject missing or `Guid.Empty` IDs without requeue; pass transport `sentTime` to `InboxProcessor` so age metrics never misread random IDs.
- **Graceful stop:** Call `BasicCancelAsync`, finish running groups (committing with `CancellationToken.None` within a bounded shutdown grace period), explicitly `BasicNackAsync(requeue: true)` all remaining buffered deliveries so restarts never burn `x-delivery-limit`, then close.
- **Crash tests:** Kill the process (1) after inbox claim before commit, (2) after handler before commit, and (3) after commit before `BasicAckAsync`. Assert 0 business effects for (1) and (2), and exactly 1 business effect for (3) after recovery.
- **Connection pool & lock waits:** Each worker holds 1 DB connection while active. Budget `Workers + ConcurrentBatches + 1 (retry) + 1 (Step 6 early claim) + 1 (LISTEN/NOTIFY) + app pool` within PostgreSQL's connection limit, and wire `lockWaitTimeout` so contending duplicates cannot pin workers indefinitely.
- **Rolling deployment test:** Run an old consumer version alongside a new producer emitting a new message type on the same queue before releasing Stage 1.

## 9. What to leave out, and why

| Feature | Why leave it out |
|---|---|
| Request and response | Blocking RPC over a broker adds temporary reply queues and timeout complexity; HTTP or gRPC is simpler and faster. Teams needing `IRequestClient` keep those endpoints on MassTransit or HTTP. |
| Routing slips | Rare; a Stage 5 saga or plain event choreography covers the same workflows. |
| In-process mediator | A direct method call does this without framework overhead. |
| Job consumers | Long-running work needs leases/heartbeats, not short PostgreSQL transactions; dedicated job libraries exist. |
| Web dashboard & consumer error DB table | Metrics, structured logs, OTel spans, DLX queues, and `IOutboxStore` dead-letter APIs already exist. Avoid extra churn tables and UI maintenance. |
| Multi-stage middleware pipeline | Adds per-message allocation and call overhead; built-in logging/OTel + at most one startup-wired wrapper delegate suffices. |
| Consumer transport abstraction before a 2nd broker | RabbitMQ per-tag acks and Kafka partition offsets do not share a clean minimal seam; build for RabbitMQ first. |
| SQL Server, MySQL | `unnest`, `FOR NO KEY UPDATE SKIP LOCKED`, `ON CONFLICT`, `LISTEN/NOTIFY`, and partitioning are PostgreSQL-specific. |
| Source generators / NativeAOT | Startup `FrozenDictionary` registration already has zero per-message reflection cost; add source-gen only if a real user needs NativeAOT. |
| In-memory transport for production | Loses messages on crash; test harness only. |

## 10. Order of work if approved

1. Finish Steps 5.7, 6, 7 and the measured Linux session. Stop if Condition 1 fails or Step 7 misses C20.
2. Confirm Decisions 1–6 (Section 11).
3. Write a focused 3-page Stage 1 spec: multi-pair batch inbox claim, native `OutboxWireFormats` naming, group DI scope + `context.Batch` + per-call captured `context.Publish`, solo execution for `x-delivery-count > 0`, `x-acquired-count` unknown-type handling, `BasicCancel` + explicit buffered `nack` shutdown, and `at-least-once` DLX with `reject-publish`. Have it reviewed.
4. Build the multi-pair batch claim in existing packages, then build the minimal `Princz.Messaging.RabbitMq` endpoint (one queue, one type, groups) and run Gates 1 and 8.
5. Add multiple types/handlers per queue, quorum topology + `ExternallyOwned` mode, reconnect/fencing, and crash + rolling-deploy tests. Run Gates 2–6.
6. Port one sample application from MassTransit to `Princz.Messaging.RabbitMq` to uncover ergonomic gaps.
7. If Decision 6 approves Stage 2, ship `Princz.Outbox.Testing` + MassTransit inbound envelope reader, then **stop** until Conditions 2–4 hold.

**Smallest useful product:** Stage 1 (plus Stage 2 if approved) — a RabbitMQ + PostgreSQL consumer runtime that processes in single-commit groups, loses no event across database and broker crashes, and drops duplicates over multi-week windows. Every piece remains useful if Stages 3–5 are never built.

## 11. Decisions for the owner

Each question states (1) the affected operation, (2) the assumptions and measurement basis, (3) every option including keeping the current default/decision, and (4) the recommendation last.

### D1. Scope gate and the Q30 Stage 1 carve-out

**Operation affected.** Starting implementation of a RabbitMQ consumer runtime after Step 7, rather than keeping the project strictly an outbox and inbox library until all four conditions of A21 hold.

**Assumptions.** Conditions 1–4 are all unmet today. In C22 the owner had no own need for a bus. `adoption-questions-q5-q30.md` Q30 allowed a small RabbitMQ consumer host after Condition 1 alone, whereas `design-v2.md` §10.4 superseded earlier texts and listed only the four conditions without that carve-out.

| Option | Advantages | Disadvantages |
|---|---|---|
| **Keep `design-v2.md` §10.4 literally** (all 4 conditions before any consumer host) | Zero extra maintenance until outside users prove demand | Delays a consumer host by at least 3+ months of external adoption even if Step 7 shows a large advantage |
| **Keep Q30's carve-out** (Stage 1 after Condition 1 + C20; Stages 3–5 wait for all 4) | Delivers a usable RabbitMQ consumer host once speed is proven; stops cleanly with no wasted work | Adds one new package to maintain before external adoption is confirmed |
| **Own need changed (replace Conditions 2–3 now)** | Unblocks Stages 3–5 immediately after Condition 1 | Commits to multi-stage bus maintenance without external demand |

**Recommendation:** Keep Q30's carve-out — allow Stage 1 **only** after Condition 1 **and** Step 7 C20 both pass, and keep all four conditions for Stages 3–5. This avoids premature bus work while letting proven benchmark results unlock the smallest useful consumer runtime.

### D2. Package structure for Stage 1

**Operation affected.** How users reference the consumer runtime and how the codebase manages transport boundaries.

**Assumptions.** Stage 1 targets RabbitMQ only; Kafka and NATS consumer endpoints are deferred until requested (and have fundamentally different offset-commit vs per-tag-ack settlement semantics).

| Option | Advantages | Disadvantages |
|---|---|---|
| **No new packages** (keep current repo scope) | Zero packaging overhead | Does not deliver Stage 1 |
| **Two packages** (`Princz.Messaging` + `Princz.Messaging.RabbitMq`) | Pre-splits transport-neutral types | Forces an unvalidated transport abstraction for a single broker |
| **One package** (`Princz.Messaging.RabbitMq`, in this repository) | Zero speculative transport interfaces; reuses existing Testcontainers and benchmark harness; can split cleanly when a 2nd broker arrives | Package name is RabbitMQ-specific until a split occurs |
| **Separate repository** | Separate release cadence | Duplicates Testcontainers, PostgreSQL fixtures, and benchmark harnesses |

**Recommendation:** One package (`Princz.Messaging.RabbitMq`) in this repository, splitting a shared core only if a second consumer broker is ever requested.

### D3. Default group size and failure fallback

**Operation affected.** Processing incoming deliveries on a new receive endpoint when one message in a group fails or a handler performs external side effects (HTTP call, email).

**Assumptions.** On a Windows workstation (lead, 8 KiB JSON), 8 workers reached 2,671/s at group size 1 and 7,554/s at group size 16; on tuned WSL2 at steady 3,000/s, groups averaged ~2.1 deliveries and cap > 4 showed no further gain. `docs/guide.md` currently sets the default to 1. With `MaxGroupSize = 16` and 1% permanent poison messages, running `x-delivery-count > 0` deliveries alone limits full-group rollback to `1 - 0.99^16 ≈ 14.9%` (versus ~61% if poison retries also join groups) [calculated].

| Option | Advantages | Disadvantages |
|---|---|---|
| **Default `MaxGroupSize = 1`, opt-in up to 16, roll back & replay 1-by-1 on failure** (current `docs/guide.md` default) | Safe for handlers with external side effects; zero poison-blast radius by default; zero happy-path savepoint cost when groups are enabled | Users needing > ~2,500/s must opt in to `MaxGroupSize = 4..16` |
| **Default `MaxGroupSize = 16`, roll back & replay 1-by-1** | High burst rate out of the box | Silently repeats healthy handlers' external side effects whenever any neighbor in the group fails; high rollback rate under poison traffic |
| **Default `MaxGroupSize = 16` with per-delivery savepoints** | Isolates failing deliveries without repeating healthy handlers | Adds 2 SQL statements per delivery on every group, violating Rule 2 |

**Recommendation:** Keep the current default `MaxGroupSize = 1` with rollback-and-replay-individually when users opt into groups (`4..16`), because safety for handlers with external side effects must be the default and high-rate database-only endpoints can opt in with one line.

### D4. Wire type naming and RabbitMQ minimum version

**Operation affected.** Matching published messages to consumer handlers across services, and handling transient DB outages vs poison messages on RabbitMQ.

**Assumptions.** Today `RabbitMqOutboxPublisher` sends `MessageTypeHelper`'s local integer id as AMQP `type` unless `OutboxWireFormats` is configured. On RabbitMQ 4.3+, `basic.nack(requeue: true)` does not count against quorum queue `x-delivery-limit`, and `x-delayed-retry-*` delays redeliveries natively; on RabbitMQ 4.0–4.2, `nack` counts and native delayed retry does not exist.

| Option | Advantages | Disadvantages |
|---|---|---|
| **Keep integer `type` ids on the wire, support RabbitMQ 4.0+** (current outbox default) | Zero change to outbox publisher | Breaks across services (two services can assign id `1` to different types); requires custom delay code on 4.0–4.2 |
| **Explicit required text wire name via `OutboxWireFormats` + RabbitMQ 4.3+ floor for Stage 1** | Refactor-safe across services; reuses existing wire-format infrastructure; zero custom delayed-retry code | Requires RabbitMQ 4.3+ for delayed retries and DB-outage `nack` isolation (4.0–4.2 users lose those guarantees) |
| **Derive wire name from C# full type name** | Less registration boilerplate | Refactoring a namespace or class breaks live queues |

**Recommendation:** Require an explicit stable text wire name through `OutboxWireFormats` and set RabbitMQ 4.3+ as the supported floor for Stage 1's quorum settlement rules, because wire identity cannot be changed cheaply after release and RabbitMQ 4.3 eliminates custom delayed-retry infrastructure.

### D5. Unknown message types during rolling deployments

**Operation affected.** An older consumer instance receives a new message type published by a newly deployed producer on the same queue.

**Assumptions.** During a rolling deployment, old and new consumer instances compete on the same queue for 1–5+ minutes. Tested on RabbitMQ 4.4.2: rejecting under `x-delivery-limit = 5` with 1 s linear delay dead-letters in ~15 s; `BasicNackAsync(requeue: true)` with `x-delayed-retry-type: all` does not increment `x-delivery-count` while incrementing `x-acquired-count` on every delivery (non-counting nacks stay at `x-delayed-retry-min` and share `x-acquired-count` with DB-outage and shutdown nacks).

| Option | Advantages | Disadvantages |
|---|---|---|
| **Immediate dead-letter (`BasicRejectAsync(requeue: false)`)** | Misrouted types leave the main queue immediately | Dead-letters valid new-type messages picked up by old instances during every rolling deploy |
| **Reject under `x-delivery-limit` + delayed retry `failed`** | Zero extra tracking logic | Dead-letters in ~15 s at limit 5 / 1 s delay — shorter than real rolling deploys |
| **Nack with `x-delayed-retry-type: all`, dead-letter (`requeue: false`) once `x-acquired-count` exceeds `UnknownTypeMaxAcquisitions`** | Survives multi-minute rolling deploys without burning `x-delivery-limit`; still bounds permanently unknown types; zero extra queues | `x-acquired-count` is a count (not a wall-clock timer) and includes outage/shutdown nacks; requires short `x-delayed-retry-min` (e.g., 1 s) so shutdown nacks also redeliver promptly |
| **Route to a dedicated `<queue>_skipped` queue (MassTransit model)** | Separates unknown types from handler crashes cleanly | Extra publisher confirm on consumer path and an extra queue to monitor/replay |

**Recommendation:** Nack under `x-delayed-retry-type: all` and dead-letter once `x-acquired-count` exceeds `UnknownTypeMaxAcquisitions` (configured alongside a short `x-delayed-retry-min` such as 1 s, plus consumer-first deployment guidance), because 15 s under `x-delivery-limit` is too short for rolling deploys while a count cap still catches genuinely misrouted types without adding a `_skipped` queue.

### D6. Stage 2 (test harness & MassTransit inbound interop) timing

**Operation affected.** Whether `Princz.Outbox.Testing` and MassTransit inbound envelope reading are built immediately after Stage 1 or wait for Conditions 2–4.

**Assumptions.** Q30 mentioned only Stage 1 after Condition 1. `Princz.Outbox.Testing` (G15) helps standalone outbox users even without a consumer host. Without inbound MassTransit reading, teams cannot migrate consumers incrementally off MassTransit.

| Option | Advantages | Disadvantages |
|---|---|---|
| **Wait for Conditions 2–4 for all of Stage 2** (strict Q30) | Minimum work before external adoption | Stage 1 has no public test harness and cannot consume from existing MassTransit producers |
| **Build `Princz.Outbox.Testing` + Stage 1 test driver now; gate MassTransit inbound on first migrating user** | Useful to all outbox users immediately; avoids building MassTransit URN/envelope parsing speculatively | First MassTransit-migrating consumer team waits for inbound interop |
| **Build all of Stage 2 right after Stage 1** | Complete incremental migration path from MassTransit day one | Expands scope beyond Q30 before Conditions 2–4 hold |

**Recommendation:** Ship `Princz.Outbox.Testing` + the Stage 1 endpoint test driver alongside Stage 1 (high leverage, low cost), and gate MassTransit inbound envelope support on either a real migrating team or Conditions 2–4.

## 12. Sources

- Repository at `3dce3a3b`: `README.md`, `Directory.Packages.props`, `docs/guide.md`, `docs/storage-layouts.md`, `docs/switch-from-masstransit.md`, `docs/2026-11-26-feature-gaps-and-interop.md`, `docs/design/2026-12-29-design-v2.md`, `docs/design/2026-12-26-adoption-questions-q5-q30.md`, `docs/design/2026-12-29-step-6-isolation.md`, `docs/performance/benchmark-rules.md`, `docs/performance/comparison-2026-11-11.md`, `docs/performance/e2e-matrix-results-2026-12-04.md`, `docs/performance/quiet-session-wsl-2026-12-07.md`.
- Source files inspected at `3dce3a3b`: `Princz.Outbox/Inbox/InboxProcessor.cs`, `Princz.Outbox/Inbox/InboxConsumerId.cs`, `Princz.Outbox/Utils/MessageTypeHelper.cs`, `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs`, `Princz.Outbox/Outbox/BackgroundService/OutboxRetryService.cs`, `Princz.Outbox/Outbox/Options/OutboxOptions.cs`, `Princz.Outbox/Outbox/Storage/OutboxWireText.cs`, `Princz.Outbox/Interop/OutboxWireFormats.cs`, `Princz.Outbox.Abstractions/Inbox/Repository/IInboxRepository.cs`, `Princz.Outbox.Abstractions/Outbox/Storage/OutboxMetadata.cs`, `Princz.Outbox.Persistence.Npgsql/Inbox/NpgsqlInbox.cs`, `Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs`, `Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs`, `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs`, `Princz.Outbox.Persistence.Npgsql/Outbox/IOutbox.cs`, `Princz.Outbox.Persistence.Npgsql/Outbox/BatchOutbox.cs`, `Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs`, `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs`, `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqMassTransitTopology.cs`, `Princz.Outbox.Transport.MassTransit/Inbox/InboxFilter.cs`, `Princz.Outbox.Transport.MassTransit/Inbox/InboxBatchConsumer.cs`.
- External references: masstransit.massient.com (feature map), archived MassTransit v9 announcement, opentransitlab.github.io/OpenTransit, RabbitMQ 4.x quorum queue / confirms / delayed retry documentation, WolverineFx 6.x documentation.
- Not run for this document: no code was compiled or executed, and no competitor was benchmarked.
