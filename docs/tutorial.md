# Step by step with the order sample

Place an order, watch its event wait for a dispatcher, and check that the shipping consumer applies the event once. Then try a transient failure, a dead-letter replay and a duplicate delivery with the same sample.

You need a local checkout, Docker with Compose, and a Bash shell such as Git Bash. Run the commands from the repository root. The sample starts PostgreSQL and RabbitMQ on loopback and uses disposable databases. The orders API listens on port 5080 and the billing service on 5081. If either port is taken, change the host port mapping in [compose.yml](../samples/compose.yml) and use the new orders API port in the commands.

## 1. Save an order while dispatch is stopped

Start the API and the consumers without the orders worker.

```bash
docker compose -f samples/compose.yml --profile apps up -d --build \
  orders-api shipping-consumer billing-service
```

When `curl -fsS http://127.0.0.1:5080/health` succeeds, define two helpers and place an order:

```bash
place_order() {
  curl -fsS http://127.0.0.1:5080/orders \
    -H 'Content-Type: application/json' \
    -d "{\"customer\":\"$1\",\"total\":12.50}" |
    sed -nE 's/.*"id":"([0-9a-f-]{36})".*/\1/p'
}

sample_sql() {
  docker exec outbox-sample-postgres psql -U postgres -d "$1" -tAc "$2"
}

order_id=$(place_order ada)
curl -fsS "http://127.0.0.1:5080/orders/$order_id"
sample_sql orders "SELECT id, processed_on_utc FROM outbox.outbox_messages
  WHERE correlation_id = '$order_id'"
```

The API returns the order, and the outbox has one row with an empty `processed_on_utc`. The EF Core interceptor added the row in the same `SaveChangesAsync` that wrote the order. In this sample the order ID is the correlation ID. The outbox row ID is a separate value: the message ID.

## 2. Start dispatch and find the shipment

```bash
docker compose -f samples/compose.yml --profile apps up -d --build orders-worker
sample_sql shipping "SELECT order_id, message_id FROM shipments WHERE order_id = '$order_id'"
```

Repeat the query until one shipment appears. Its `message_id` is the outbox row's `id`. The worker keeps published rows with `processed_on_utc` set (`MarkProcessed`, the default completion), so the outbox row from step 1 now has a timestamp. Cleanup deletes it after the worker's `ProcessedRetentionDuration` of one hour.

## 3. Observe retries

```bash
flaky_id=$(place_order flaky-1)
sample_sql orders "SELECT retry_count, processed_on_utc FROM outbox.outbox_messages
  WHERE correlation_id = '$flaky_id'"
```

The worker wraps its publisher in a [fault-injecting publisher](../samples/Orders.Worker/FaultInjectingPublisher.cs). For a customer named `flaky*` it reports `Failed` on the first two attempts. Repeat the query after a few seconds. Expect `retry_count = 2` and a completion timestamp. Check that the order shipped once.

```bash
sample_sql shipping "SELECT count(*) FROM shipments WHERE order_id = '$flaky_id'"
```

## 4. Replay a dead letter

```bash
poison_id=$(place_order poison-1)
sample_sql orders "SELECT id FROM outbox.outbox_messages
  WHERE correlation_id = '$poison_id' AND failed_permanently_on_utc IS NOT NULL"
```

Repeat the query until it returns an ID. For a customer named `poison*` the sample publisher reports `Rejected` the first time it sees the message, which dead-letters it without a retry. The shipment count for this order stays zero. Replay the message through the sample API.

```bash
dead_id=$(sample_sql orders "SELECT id FROM outbox.outbox_messages
  WHERE correlation_id = '$poison_id' AND failed_permanently_on_utc IS NOT NULL")

curl -fsS -X POST "http://127.0.0.1:5080/admin/outbox/dead-letters/$dead_id/replay"
sample_sql shipping "SELECT order_id, message_id FROM shipments WHERE order_id = '$poison_id'"
```

The API returns HTTP 202. The replay keeps the message ID and content and resets the retry state. Repeat the shipment query until that ID appears.

## 5. Observe a duplicate delivery

A dispatcher publishes a message again when the broker confirmed it but the outcome commit was lost:

```mermaid
sequenceDiagram
    participant W as First dispatcher
    participant DB as PostgreSQL
    participant B as RabbitMQ
    participant R as Next dispatcher
    W->>DB: Claim message M
    W->>B: Publish M
    B-->>W: Confirm M
    Note over W,DB: The dispatcher stops before saving the outcome
    DB->>DB: Roll back and release the row lock
    R->>DB: Claim pending message M
    R->>B: Publish M with the same message ID
    B-->>R: Confirm M
    R->>DB: Save the outcome and commit
```

The first delivery can already have reached the consumer. Simulate this for the order from step 1, as [the smoke test](../samples/smoke.sh) does: in the disposable sample database, clear the completion timestamp so the row is pending again.

```bash
message_id=$(sample_sql shipping "SELECT message_id FROM shipments WHERE order_id = '$order_id'")
sample_sql orders "UPDATE outbox.outbox_messages SET processed_on_utc = NULL
  WHERE id = '$message_id'"
```

After the worker's next poll (5 seconds), check the consumer log and the counts:

```bash
docker compose -f samples/compose.yml --profile apps logs shipping-consumer |
  grep "$message_id was already processed"

sample_sql shipping "SELECT count(*) FROM shipments WHERE order_id = '$order_id'"
sample_sql shipping "SELECT count(*) FROM outbox.inbox_messages WHERE message_id = '$message_id'"
```

The consumer logs that it skipped the duplicate (a Debug message, which the sample's settings enable). Both counts stay at one. See [Consuming with the inbox](../README.md#consuming-with-the-inbox) for the inbox transaction.

## Clean up and check rollback

Stop the sample and delete its data.

```bash
docker compose -f samples/compose.yml --profile apps down -v
```

With the .NET 10 SDK and Docker, run the [writer rollback test](../Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs). It checks that disposing an uncommitted unit of work leaves no outbox rows.

```bash
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release \
  --filter FullyQualifiedName~Writer_DisposeWithoutCommit_RollsBackAndCanBeRepeated
```

To repeat the delivery exercises automatically, run `bash samples/smoke.sh`. The [sample map](../samples/README.md) lists the other scenarios: bulk writes, order cancellation and the Npgsql payment capture.
