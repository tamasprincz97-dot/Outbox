# Samples

Three small apps that use the library together, end to end: an orders API writes an order and its `OrderPlaced` event in
one transaction, a worker publishes the event to RabbitMQ, and a shipping consumer handles it once through the inbox.
They reference the library projects in this repository and are built by `Samples.sln`, not by `Princz.Outbox.sln`.

```
POST /orders ─► Orders.Api ── one transaction ──► orders DB: orders + outbox.outbox_messages
                                                        │
                Orders.Worker (dispatcher) ◄── claims ──┘
                        │ RabbitMqOutboxPublisher, exchange sample.orders, key order.placed
                        ▼
                Shipping.Consumer (MassTransit, InboxConsumer<OrderPlaced>)
                        └── one transaction ──► shipping DB: outbox.inbox_messages + shipments
```

| Project | Shows |
|---|---|
| `Contracts` | `OrderPlaced`, an `OutboxEvent` with a stable type id. It references `Princz.Outbox.Abstractions` only. |
| `Orders.Api` | `OrdersDbContext` derives from `OutboxDbContext` and adds `orders`. `OutboxSaveChangesInterceptor` is added to the context, and `POST /orders` calls `AddPendingMessage(db, ...)` before `SaveChangesAsync`, so the order row and the outbox row commit together or not at all. The API runs no dispatcher. Its migrations: the generated `InitialCreate` plus the hand-written `OutboxPostCreate`, which runs `OutboxSchema.PostCreateSql`. |
| `Orders.Worker` | The dispatcher's own deployment: `AddOutboxServices<OutboxDbContext>()` and `AddOutboxProcessorBackgroundService()`. It opens the RabbitMQ connection at startup, declares the exchange, creates `RabbitMqOutboxPublisher` and registers it as the singleton `IOutboxPublisher`. |
| `Shipping.Consumer` | A MassTransit receive endpoint bound to the producer's exchange. It reads raw JSON, because `RabbitMqOutboxPublisher` sends the stored payload without MassTransit's envelope. `OrderPlacedConsumer` derives from `InboxConsumer<OrderPlaced>` and adds a shipment on `session.DbContext`. `AddInboxServices<ShippingDbContext>()` commits the shipment together with the inbox marker. |

## Run it

You need Docker and the .NET 10 SDK. From the repository root:

```bash
docker compose -f samples/compose.yml up -d --wait     # outbox-sample-postgres on 127.0.0.1:55442, outbox-sample-rabbitmq on 127.0.0.1:55673
dotnet run --project samples/Shipping.Consumer         # terminal 1: creates the shipping database
dotnet run --project samples/Orders.Api                # terminal 2: creates the orders database tables, listens on http://127.0.0.1:5080
dotnet run --project samples/Orders.Worker             # terminal 3

curl -s -X POST http://127.0.0.1:5080/orders -H 'Content-Type: application/json' -d '{"customer":"ada","total":12.50}'
curl -s http://127.0.0.1:5080/orders/<id>
docker exec outbox-sample-postgres psql -U postgres -d shipping -c 'SELECT * FROM shipments'

docker compose -f samples/compose.yml down -v
```

Or run all five in containers: `docker compose -f samples/compose.yml --profile apps up -d --build`.

What to look for:

- `SELECT id, processed_on_utc FROM outbox.outbox_messages` in the `orders` database: one row per order. The worker sets
  `processed_on_utc` once the broker has confirmed the publish. It polls every second (`PollInterval`), because without
  `AddOutboxListenNotify` a commit in the API cannot wake another process.
- The outbox row id is the event's `OutboxMessageId`. The same id is the AMQP `message-id`, `shipments.message_id` and
  `outbox.inbox_messages.message_id` in the `shipping` database.
- On the first start, the API and the consumer each log one EF Core `fail:` line, and both are expected. The API's
  comes from the query against `__EFMigrationsHistory`, which does not exist yet. The consumer's comes from connecting
  to the `shipping` database before it is created. `MigrateAsync` then creates what is missing, and both apps start
  normally.

## At least once, and what the inbox does

The worker publishes a message, then saves its outcome. A crash or a lost reply between the two publishes the message
again, so delivery is at least once and never exactly once. The consumer's inbox removes the duplicates.
`InboxConsumer<T>` inserts a marker (message id plus consumer id) in a transaction. If the marker already exists, the
message is skipped and acknowledged without running the handler. Otherwise the handler's writes commit together with the
marker. If the handler fails, both roll back and the redelivery runs it again. The handler must not commit or save itself.
Effects outside the shipping database, such as an e-mail, need their own idempotency.

`samples/smoke.sh` checks all of this. It starts the services, the three apps and N orders (`SMOKE_ORDERS`, default 20),
and waits until each order has one shipment. Then it marks one outbox row unprocessed again, as if the worker had crashed
before saving, and checks three things: the worker publishes the row again, the consumer logs `... was already processed,
skipping message`, and no second shipment exists. `shipments.order_id` is the primary key, so a duplicate that got past
the inbox would fail its insert. CI runs the script (`.latchkey/workflows/samples.yml`). Options are at the top of the
script. `SMOKE_REUSE_SERVICES=true` uses the `outbox-sample-*` containers from `compose.yml` that already run and leaves
them running. The checks count only the orders the run places, so earlier orders in those databases do not matter.
`SMOKE_TIMEOUT` (default 300 s) bounds the waits after the build, and each HTTP request has a 10 s limit.

## Kept out on purpose

- The apps apply their own migrations at startup. In production, apply them as a deploy step
  (`dotnet ef migrations script --idempotent`).
- The shipping database also gets the outbox tables, because `OutboxDbContext` maps all three. The consumer does not use them.
- No LISTEN/NOTIFY, retention cleanup (`AddOutboxCleanupService`), MessagePack serializer, Split layout or telemetry. See
  the [main README](../README.md) for each.
