---
paths:
  - "Princz.Outbox.Test/**"
---

# Tests

- xUnit 2 with real PostgreSQL and RabbitMQ from Testcontainers. Tests run against the real server; an in-memory fake is used only for the dispatcher's own logic.
- Run tests in Release. The allocation tests are skipped in Debug.
- A new behaviour gets a test. A test name is a sentence: `Subject_Condition_Outcome`.
- A test that pins existing behaviour changes only when that behaviour is meant to change, and the release notes then say so.

## Both table layouts

- A suite that must pass on both layouts derives from `LayoutDbTestBase(LayoutDatabases, layout)` and has two sealed subclasses in one collection. `OutboxDispatcherContractTests` shows the pattern.
- Other suites run against `TestLayout.Current`, which `OUTBOX_TEST_LAYOUT` selects.
- Raw SQL uses `Tables.State`, `Tables.FirstInsert` and `Tables.Truncate`, so it fits either layout.

## Helpers that already exist

- `MemoryOutboxStore` and `FakeOutboxReadBatch`: an in-memory store for dispatcher tests, which records what was saved.
- `PoolSessions`: counts a data source's sessions through `pg_stat_activity`. Npgsql's own pool statistics are internal.
- `CountingConnection`, `GatedConnection` and `OversizedGate` (in `RabbitMqOutboxPublisherTests.cs`): count channels and sends, and hold a send back until the test lets it go.
- `NpgsqlOutboxReadBatch.Connection`: the batch's own connection, for failure tests only.
- `RabbitMqPublisherFixture` (one broker per class; connects over AMQP 0.9.1 and 1.0), `Amqp10TestBroker` (a queue with a connection of each protocol), `Polling.WaitUntil`, `TestBatches.Fill` and `TestBatches.Unset`, and `TestDbTestBase.SeedAsync` and `Dispatcher` for a dispatch test over raw rows.
- `KafkaPublisherFixture` (one broker for every Kafka class, of both clients; reads back with a Confluent consumer) and `KafkaDekafTestSupport`.

## Failures without timing

Make a failure certain instead of racing for it:

- To fail the transaction that follows a commit, run `SET default_transaction_read_only = on` on the batch's connection. The open transaction stays writable, and the next one rejects a locking read.
- To break a connection, call `pg_terminate_backend` and wait until the backend has left `pg_stat_activity` before you continue. Npgsql then clears the whole pool, so idle connections of that data source go too.
- To hold a publish, use a `TaskCompletionSource` in the publisher and release it in a `finally`.

## Known noise

On 2026-11-09, `BrokerOutageTests` and some `InboxIdempotencyTests` failed now and then when the whole suite ran under load, and passed alone. The full runs of 2026-11-11 did not show it. If one of them fails in a full run, run it alone before you look for a cause.
