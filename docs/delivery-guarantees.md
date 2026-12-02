# Transactional outbox and inbox

An order API needs to save an order and tell shipping that the order was placed. If it commits the order and then sends a message, the process can stop between those two operations. If it sends first, shipping can receive an event for an order that never commits.

The outbox makes the first step a single PostgreSQL transaction. It writes the order and an outbox row together. After commit, a dispatcher can find the row and publish it, even if the API that created it has stopped. If the order rolls back, its outbox row rolls back with it.

## Follow one message

1. **Write.** The producer creates an event with a unique, nonempty `OutboxMessageId`. A stable integer type ID lets the dispatcher interpret the stored payload. Register the mapping in each producer and dispatcher.
2. **Claim.** A dispatcher selects pending rows with `FOR NO KEY UPDATE SKIP LOCKED`. Separate workers can claim different rows while the database locks each claimed row.
3. **Publish and record the result.** The publisher reports the result to the dispatcher. The dispatcher records the outcome and commits. Transient errors can be retried. Rejected messages and exhausted retries go to the dead letters.
4. **Consume.** An inbox identifies a delivery by its consumer ID and message ID. It commits the inbox marker in the same PostgreSQL transaction as the handler's database changes. If a delivery is repeated while its marker still exists, the inbox skips the handler.

See [the dispatch and inbox diagrams](diagrams.md) for what happens at each commit.

## Delivery and ordering

Publishing is **at least once**. For example, RabbitMQ can accept a message and the dispatcher's database connection can fail before it commits the outcome. A later dispatcher can publish the same row again. The message ID stays the same, which gives the consumer a stable deduplication key.

Inbox deduplication covers database work performed on the inbox transaction while the marker is retained. Use an idempotency key or a separate transactional outbox for an HTTP call, email, or other side effect outside that transaction. Set inbox retention to cover your replay and broker redelivery windows.

Delivery can be reordered by retries, concurrent batches, and multiple workers. The [shipping sample](../samples/Shipping.Consumer) stores the order version and conditionally updates the shipment so a late event cannot undo a newer state.

## Broker acknowledgement and consumer commit

| Path | When a publish is reported successful |
| --- | --- |
| Direct RabbitMQ AMQP 0.9.1 | The broker confirms a routable publish on the configured channel. Persisted delivery depends on the message and queue settings. |
| Direct RabbitMQ AMQP 1.0 | The broker returns an accepted delivery disposition. Check the queue's durability and routing settings. |
| Direct Kafka | The configured Kafka producer receives a successful delivery result. Check the required acknowledgement and replica settings for your deployment. |
| Direct NATS JetStream | The publisher receives a JetStream publish acknowledgement. Stream storage and replication determine durability. |
| MassTransit or Wolverine bus adapter | The configured bus completes its publishing operation. Confirmations and buffered handoffs depend on the bus and transport configuration. |

Broker acknowledgement and a consumer's business commit are separate milestones. A RabbitMQ publisher confirm can come before the consumer starts processing. Once an inbox handler commits, the retained marker lets a subsequent delivery skip its database work. Delivery order across workers and retries stays independent of these acknowledgements.

See [the benchmark guarantee table](benchmarks.md#guarantees-by-scenario) for the actual settings and checks used in the published measurements.

## Where to go next

- [Try the order tutorial](tutorial.md) to see rollback, retries, and replay.
- [Choose an integration](integrations.md) for your producer, dispatcher, and consumer.
- [Set retention and retry policy](configuration.md) before deploying.
