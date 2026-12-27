# Samples

Four small apps that use the library together, end to end, covering every way to write, dispatch, publish, store and
consume a message that the library offers. They reference the library projects in this repository and are built by
`Samples.sln`, not by `Princz.Outbox.sln`.

```
POST /orders, /orders/bulk, /orders/{id}/cancel
        │
        ▼
Orders.Api (EF Core) ── one transaction ──► orders DB: orders + outbox.outbox_messages (SingleTable)
        │ NOTIFY after commit                     │
        ▼                                         │ claims (FOR NO KEY UPDATE SKIP LOCKED)
Orders.Worker (dispatcher, LISTEN) ◄──────────────┘
        │ FaultInjectingPublisher ─► RabbitMqOutboxPublisher, exchange sample.orders
        │   order.placed / order.cancelled (RoutingKeyForType), raw JSON bytes as stored
        ├──────────────────────────────────────────────┐
        ▼                                              ▼
Shipping.Consumer (MassTransit, EF inbox)       Billing.Service (MassTransit, Npgsql inbox)
  shipping DB: shipments + inbox_messages         billing DB: payments + inbox_messages
        ▲                                            │ POST /payments/{id}/capture (Npgsql unit of work)
        │                                            ▼
        │                                         outbox (Split layout, partitioned, zstd MemoryPack,
        │                                          deleted when published), dispatched in-process,
        │                                          woken by the WAL watcher
        └──── PaymentCaptured, MassTransit envelope ◄─ MassTransitOutboxPublisher

Shipping.Consumer also publishes: ShipmentReleased, written by an inbox handler, goes to a queue that no sample app reads
```

## What each part shows

| Project | Shows |
|---|---|
| `Contracts` | `OrderPlaced` and `OrderCancelled` (`OutboxEvent`, `IOutboxCorrelated`, an order version for consumers to drop stale events) `PaymentCaptured` (`IOutboxEvent` with `[MemoryPackable, MessagePackObject]` contracts) and `ShipmentReleased`. `SampleEvents` lists the stable type ids. The contracts reference the Abstractions plus MemoryPack and MessagePack, for the attributes. |
| `Shared` | `SampleTelemetry`, linked into every app: an `ActivityListener` that records activities, so rows written in a request store its `traceparent`, and a `MeterListener` that totals the `Princz.Outbox` instruments, logs them every 10 s and serves them at `/metrics`. |
| `Orders.Api` | EF Core producer. `OrdersDbContext` derives from `OutboxDbContext`. `AddOutboxWriter` registers the serializer and the interceptor, and `UseOutbox(sp)` attaches it to the context. `POST /orders` uses `OutboxSaveChangesInterceptor.AddPendingMessage(db, ...)` (bound to the context). `POST /orders/bulk` binds each order's event to the context the same way, so all of them are written by one `SaveChanges`. `POST /orders/{id}/cancel` builds an `EFCoreOutboxUnitOfWork<T>` around its own context and transaction, so the order update and the outbox row commit together. The interceptor and unit of work signal `AddOutboxListenNotify`'s notifier after commit. `/admin/outbox/backlog`, `/admin/outbox/dead-letters` and `.../{id}/replay` use `IOutboxStore` (`GetBacklogAsync`, `GetDeadLettersAsync`, `ReplayAsync`) through `AddOutboxServices<OrdersDbContext>()`. It runs no dispatcher. |
| `Orders.Worker` | The dispatcher as its own deployment: `AddOutboxServices<OutboxDbContext>(OutboxDispatchConnections.Pooled)`, `AddOutboxCompletion(MarkProcessed)` from `Worker:Completion` (so published rows stay, with their `processed_on_utc`, until retention), `AddOutboxProcessorBackgroundService()`, `AddOutboxCleanupService()`, `AddOutboxListenNotify`, and `OutboxOptions` with configurable concurrency, `ClaimWithSave`, `BatchPublish`, short `RetryIntervals` and retention. `RabbitMqOutboxPublisher` gets `RoutingKeyForType` and the store's `Serializer`. `FaultInjectingPublisher`, a custom `IOutboxBatchPublisher` around it, returns `Rejected` for customers named `poison*`, which go to the dead letters, and `Failed` with `RetryAfter` twice for customers named `flaky*`. It reads the customer from the stored JSON with a `Utf8JsonReader` and passes every other message and batch through without allocating. `SAMPLE_FAULT_INJECTION=off` registers the RabbitMQ publisher alone, for measuring the dispatcher without the wrapper (smoke.sh needs it on; see [Switches](#switches)). |
| `Shipping.Consumer` | EF inbox (`AddInboxServices<ShippingDbContext>()`). `OrderPlaced` can opt in to `InboxBatchConsumer<T>`, and the consumers write on `session.DbContext`. `OrderPlaced` and `OrderCancelled` arrive as raw JSON from the orders exchange, each on its own routing key and endpoint. Both use `INSERT ... ON CONFLICT` statements, and the cancellation checks the stored version in the conflict branch. `PaymentCaptured` arrives in MassTransit's envelope from billing, on the default topology. Its handler marks the shipment paid with an `UPDATE ... RETURNING status`, so that a cancellation at the same moment is either seen or waits, and publishes `ShipmentReleased` with `AddPendingMessage(db, ...)`: the inbox marker, the shipment and the event commit together. The service dispatches this outbox itself (`AddOutboxServices<ShippingDbContext>()`, `AddMassTransitOutboxPublisher()`, `AddOutboxProcessorBackgroundService()`) and runs the cleanup. |
| `Billing.Service` | The direct Npgsql path in one process. The database is created from `outbox-split.sql` plus `OutboxPartitioning.EnableSql`, and the service registers `AddOutboxStorageLayout(Split)` and `AddOutboxPartitioning()`, and opts in to `AddOutboxCompletion(DeleteMessage)` (the library default is `MarkProcessed` since 0.1.1). `AddNpgsqlOutboxServices` runs with a writer mode from config (`Array`, `Batch` or `Copy`) and a separate dispatch data source (`UseOutboxDispatchSettings`, `synchronous_commit=off`, `Pooled`). `AddOutboxWalWatcher` is on by default. `OrderPlaced` comes in through `AddNpgsqlInboxServices` on `session.Transaction`, with a fixed `ConsumerId`. `POST /payments/{id}/capture` enlists its `UPDATE` on `INpgsqlOutboxUnitOfWork.Connection`/`.Transaction`. `PaymentCaptured` goes out through `AddMassTransitOutboxPublisher()`. `Billing:Serializer` picks the stored format: `json`, `messagepack`, `messagepack-lz4`, `messagepack-native`, `memorypack` or `zstd-memorypack` (the default, with `billing-v1.zdict`, trained by `dotnet run -- train-dictionary`). |

## Run it

You need Docker and the .NET 10 SDK. From the repository root:

```bash
docker compose -f samples/compose.yml up -d --wait     # outbox-sample-postgres (wal_level=logical) on 127.0.0.1:55442, outbox-sample-rabbitmq on 127.0.0.1:55673
dotnet run --project samples/Shipping.Consumer         # terminal 1: creates the shipping database
dotnet run --project samples/Billing.Service           # terminal 2: creates the billing database, http://127.0.0.1:5081
dotnet run --project samples/Orders.Api                # terminal 3: creates the orders tables, http://127.0.0.1:5080
dotnet run --project samples/Orders.Worker             # terminal 4

id=$(curl -s -X POST http://127.0.0.1:5080/orders -H 'Content-Type: application/json' -d '{"customer":"ada","total":12.50}' | sed -E 's/.*"id":"([^"]+)".*/\1/')
curl -s -X POST http://127.0.0.1:5081/payments/$id/capture
curl -s -X POST http://127.0.0.1:5080/orders/$id/cancel -H 'Content-Type: application/json' -d '{"reason":"test"}'
curl -s -X POST http://127.0.0.1:5080/orders -H 'Content-Type: application/json' -d '{"customer":"poison-1","total":1}'
curl -s http://127.0.0.1:5080/admin/outbox/dead-letters   # then POST .../dead-letters/<id>/replay
curl -s http://127.0.0.1:5080/metrics
docker exec outbox-sample-postgres psql -U postgres -d shipping -c 'SELECT * FROM shipments'

docker compose -f samples/compose.yml down -v
```

Or run all six in containers: `docker compose -f samples/compose.yml --profile apps up -d --build`.

What to look for:

- `SELECT id, retry_count, processed_on_utc, failed_permanently_on_utc, correlation_id, traceparent FROM outbox.outbox_messages`
  in `orders`: one row per event. The id is the event's `OutboxMessageId`, the AMQP `message-id` and both inbox keys. The
  correlation id is the order id; the traceparent is the request's.
- In `billing`, `outbox.outbox_message_records` and `outbox.outbox_message_state` stay empty once dispatch catches up
  (`DeleteMessage`), and `\d+ outbox.outbox_message_records` lists the daily partitions. `SELECT * FROM pg_replication_slots`
  shows the WAL watcher's temporary slot.
- On the first start, the API and the consumer each log one EF Core `fail:` line, and both are expected. The API's
  comes from the query against `__EFMigrationsHistory`, which does not exist yet. The consumer's comes from connecting
  to the `shipping` database before it is created. `MigrateAsync` then creates what is missing, and both apps start
  normally. The worker's `fail: Princz.Outbox.OutboxDispatcher` lines for `flaky*` and `poison*` customers are the
  injected failures.

## Switches

Each app reads these at startup. Set them in its `appsettings.json` or as environment variables (`:` becomes `__`, for
example `Billing__CommitWithInsert=true`). They exist so the sample-apps benchmark (`benchmarks/Outbox.SampleApps`) can
run arms against the same apps; the defaults are what the smoke run and the docs describe.

| Switch | App | Values (default first) | What it changes |
|---|---|---|---|
| `SAMPLE_FAULT_INJECTION` (environment only) | Orders.Worker | unset or any value; `off` | `off` registers `RabbitMqOutboxPublisher` alone, without `FaultInjectingPublisher`, to price the wrapper. `flaky*` and `poison*` customers are then published like any other, so smoke.sh fails with it off. |
| `SAMPLE_TELEMETRY_RAW` (environment only) | all four | unset; a file path | Keeps every library histogram measurement with its time in memory and writes them to the file when the host stops gracefully (`Shared/SampleTelemetry.cs`). Unbounded: for runs of minutes. |
| `Worker:Completion` | Orders.Worker | `MarkProcessed` (set in its `appsettings.json`); `Default`, `DeleteMessage`, `DeleteInline` | `Default` or an empty value registers no completion, so the library default, `MarkProcessed` (since 0.1.1), applies. smoke.sh and the benchmark's `published` stage read `processed_on_utc`, so both need `MarkProcessed`. |
| `Worker:ConcurrentBatches` | Orders.Worker | `1`; `1`–`16` | Controls the dispatcher's overlapping PostgreSQL claim transactions. `4` is an example for draining a backlog while the inbox batches deliveries. |
| `Billing:CommitWithInsert` | Billing.Service | `false`; `true` | Sets `OutboxOptions.CommitWithInsert`: the capture's COMMIT goes in the outbox insert's round trip. For `Billing:WriterMode` `Array` or `Batch` only: binary COPY cannot carry the COMMIT, so `Copy` with `true` stops Billing.Service at startup with an `InvalidOperationException`. See the option's remarks for the wider ambiguous window on a lost connection. |
| `Samples:PooledDbContextFactory` | Orders.Api, Shipping.Consumer | `false`; `true` | `AddPooledDbContextFactory` instead of `AddDbContextFactory`, so contexts are reused from a pool. The scoped `OrdersDbContext` of Orders.Api is then leased from the pool too. |
| `Samples:OrderPlacedInboxBatch` | Shipping.Consumer | `1`; larger values enable batching | `16` caps each inbox transaction at 16 deliveries. The endpoint allows a partial batch to start after 10 ms from its first delivery, and runs up to 8 batches at a time. The batch claims inbox markers together and inserts shipments in one SQL statement. Both modes use the same queue and inbox consumer ID. MassTransit settles the batch after the inbox transaction commits. |
| `Billing:WriterMode`, `Billing:Serializer`, `Billing:WalWatcher` | Billing.Service | `Array`, `zstd-memorypack`, `true` | As described in the table above. |

## At least once, and what the inbox does

The worker publishes a message, then saves its outcome. A crash or a lost reply between the two publishes the message
again, so delivery is at least once and never exactly once. The consumers' inboxes remove the duplicates.
`InboxConsumer<T>` inserts a marker (message id plus consumer id) in a transaction. If the marker already exists, the
message is skipped and acknowledged without running the handler. Otherwise the handler's writes commit together with the
marker. If the handler fails, both roll back and the redelivery runs it again. The handler must not commit or save itself.
Effects outside the consumer's database, such as an e-mail, need their own idempotency.

Billing and Shipping use the same MassTransit endpoint retry policy for PostgreSQL restarts. The policy allows 30 retries
with two seconds between attempts for connection failures and PostgreSQL shutdown or startup errors.
[A database restart on a MassTransit endpoint](../docs/guide.md#a-database-restart-on-a-masstransit-endpoint).

Delivery has no per-entity order either: batches publish concurrently and retries take their own lane. The order events
carry the order's version, and the shipping consumer drops an event older than the one it applied. Its two order
endpoints can also handle the events of one order at the same moment, in separate transactions, so neither handler reads
and then inserts: each is one upsert, and PostgreSQL makes the second wait for the first and take its conflict branch.

## Queues exist before the first publish

RabbitMQ routes a message only to the queues bound at that moment. Publisher confirms and `mandatory` do not help: the
broker confirms a message that reached one consumer's queue while another consumer's queue did not exist yet, and that
consumer never sees it. So each publisher declares the queues it must reach before it publishes. `Orders.Worker` declares
`OrderTopology.Subscriptions` at startup, before its dispatcher runs. Billing declares shipping's `PaymentCaptured` queue
through MassTransit's publish topology (`BindQueue`), and shipping does the same for `ShipmentReleased`. The consumers can then start in any order and later: their
messages wait in the queues. A new consumer queue goes in that list too.

`samples/smoke.sh` checks all of this, in eight scenarios listed at its top: orders through the interceptor, a bulk
request, a cancellation, a payment capture, a flaky order, a poison order with replay, a forced redelivery the inboxes
skip, and the traceparent, correlation id and metrics. No CI job runs it at present (`.latchkey/workflows/samples.yml`
is dormant), so run it by hand before a release. Options are at the top of the script. `SMOKE_REUSE_SERVICES=true` uses
the `outbox-sample-*` containers from `compose.yml` that already run and leaves them running. Most checks count only the
rows of the run's own orders, but the billing outbox must be empty, so reuse needs an idle billing service.
`SMOKE_TIMEOUT` (default 300 s) bounds the waits after the build, and each HTTP request has a 10 s limit.

## Kept out on purpose

- The apps create their own schemas at startup. In production, apply them as a deploy step
  (`dotnet ef migrations script --idempotent`, and `outbox-split.sql` plus the partitioning SQL for billing).
- `AddInboxServices()` without a type argument (it shares the scope's `OutboxDbContext` with the handler),
  `OutboxSplitDbContext` (the Split layout on the EF path), `OutboxWriterMode.Copy`/`Batch` and the other serializers are
  one setting away (`Billing:WriterMode`, `Billing:Serializer`) but the smoke run uses only the defaults.
- A hand-written RabbitMQ.Client consumer that decodes the stored formats itself (`OutboxContentTypes.TryGetFormat`,
  `serializer.DeserializeMemory`). The consumers here use MassTransit.
- OpenTelemetry. `SampleTelemetry` stands in for it without the packages.
