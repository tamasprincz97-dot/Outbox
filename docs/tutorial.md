# Step by step with the order sample

Place an order, watch its event wait for a dispatcher, and verify that the shipping consumer applies the event once. Then try a transient failure and a dead-letter replay using the same sample.

Use a local Outbox checkout, Docker with Compose, and a Bash shell such as Git Bash. Run the commands from the repository root. The sample starts PostgreSQL and RabbitMQ on loopback and uses disposable databases. If ports 5080 or 5081 are occupied, choose free host port mappings and use the mapped orders API port in the commands.

## 1. Save an order while dispatch is stopped

Start the API and consumers without the orders worker.

```bash
docker compose -f samples/compose.yml --profile apps up -d --build \
  orders-api shipping-consumer billing-service
```

When `curl -fsS http://127.0.0.1:5080/health` returns successfully, define two helpers and place an order:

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

You should see the order in the API and one outbox row with an empty `processed_on_utc`. The EF Core interceptor added the row in the same `SaveChangesAsync` that wrote the order. The order ID is the correlation ID in this sample. The outbox row ID is a separate value used to identify the event.

## 2. Start dispatch and find the shipment

```bash
docker compose -f samples/compose.yml --profile apps up -d --build orders-worker
sample_sql shipping "SELECT order_id, message_id FROM shipments WHERE order_id = '$order_id'"
```

Repeat the query until one shipment appears. Its `message_id` matches the original outbox row's `id`. The worker opts into `MarkProcessed` for the exercise, so you can also query the outbox row again and see `processed_on_utc` populated.

## 3. Observe retries

```bash
flaky_id=$(place_order flaky-1)
sample_sql orders "SELECT retry_count, processed_on_utc FROM outbox.outbox_messages
  WHERE correlation_id = '$flaky_id'"
```

The sample publisher reports a transient failure on the first two attempts. Repeat the query after a few seconds. Expect `retry_count = 2` and a completion timestamp. Verify one shipment with this query.

```bash
sample_sql shipping "SELECT count(*) FROM shipments WHERE order_id = '$flaky_id'"
```

## 4. Replay a dead letter

```bash
poison_id=$(place_order poison-1)
sample_sql orders "SELECT id FROM outbox.outbox_messages
  WHERE correlation_id = '$poison_id' AND failed_permanently_on_utc IS NOT NULL"
```

Repeat the query until it returns an ID. The sample publisher rejects this message on its first appearance. The shipment count for this order should be zero. Replay the message through the sample API.

```bash
dead_id=$(sample_sql orders "SELECT id FROM outbox.outbox_messages
  WHERE correlation_id = '$poison_id' AND failed_permanently_on_utc IS NOT NULL")

curl -fsS -X POST "http://127.0.0.1:5080/admin/outbox/dead-letters/$dead_id/replay"
sample_sql shipping "SELECT order_id, message_id FROM shipments WHERE order_id = '$poison_id'"
```

The API returns HTTP 202. The replay keeps the original message ID. Repeat the shipment query until that ID appears.

## 5. Observe a duplicate delivery

For the order from step 1, use the same simulation as [the smoke test](../samples/smoke.sh). In the disposable sample database, clear the completion timestamp to model a broker-confirmed publish whose database outcome was lost.

```bash
message_id=$(sample_sql shipping "SELECT message_id FROM shipments WHERE order_id = '$order_id'")
sample_sql orders "UPDATE outbox.outbox_messages SET processed_on_utc = NULL
  WHERE id = '$message_id'"

docker compose -f samples/compose.yml --profile apps logs shipping-consumer |
  grep "$message_id was already processed"

sample_sql shipping "SELECT count(*) FROM shipments WHERE order_id = '$order_id'"
sample_sql shipping "SELECT count(*) FROM outbox.inbox_messages WHERE message_id = '$message_id'"
```

After the worker's next poll, the consumer logs that it skipped the duplicate. Both counts remain one.

## Clean up and check rollback

Stop the sample and remove its disposable data.

```bash
docker compose -f samples/compose.yml --profile apps down -v
```

With the .NET 10 SDK and Docker, run the [writer rollback test](../Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs) to verify that disposing an uncommitted unit of work leaves no outbox rows.

```bash
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release \
  --filter FullyQualifiedName~Writer_DisposeWithoutCommit_RollsBackAndCanBeRepeated
```

To repeat the delivery exercises automatically, run `bash samples/smoke.sh`. See the [sample map](../samples/README.md) for additional scenarios, including bulk writes, order cancellation, and Npgsql payment capture.
