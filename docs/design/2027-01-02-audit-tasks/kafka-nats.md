# Kafka and NATS: tasks, samples and evidence (2027-01-02)

Each fact is marked MEASURED (a probe of today), READ (file and line in a local copy of main, or a URL) or REASONED.
Times decide nothing here; the probes count requests and bytes. Probe source: `kafka-nats/probe/Program.cs`, output `all.log`, `all2.log`, `all3.log`.

## 1. Probes

Setting: Kafka 4.4.0 in Docker, one broker, .NET 10, Confluent.Kafka 2.16.0, Dekaf 1.36.1.

### 1.1 Sticky partition at `linger.ms=0`

100 bursts for each row, null key, 512 B, five headers, 12 partitions, `acks=all`, idempotence, `linger.ms=0`. Produce requests come from
the statistics of librdkafka. MEASURED, one run.

| `sticky.partitioning.linger.ms` | Burst | Partitions in a burst | Produce requests for a burst |
|---|---:|---:|---:|
| not set (as the publisher today) | 16 | 9.0 | 9.89 |
| not set | 100 | 12.0 | 17.90 |
| 1 | 16 | 1.0 | 1.89 |
| 1 | 100 | 1.0 | 2.30 |
| 10 | 16 | 1.0 | 1.95 |
| 10 | 100 | 1.0 | 2.30 |

Cause, READ in librdkafka v2.16.0: an unset value becomes `min(900000, 2 * linger)`, so 0 (`src/rdkafka_conf.c:4656-4658`), and 0 turns the
sticky path off (`src/rdkafka_topic.c:406`).
https://raw.githubusercontent.com/confluentinc/librdkafka/v2.16.0/src/rdkafka_conf.c
https://raw.githubusercontent.com/confluentinc/librdkafka/v2.16.0/src/rdkafka_topic.c

With `KeyByCorrelationId` rows that have a key do not change. Dekaf without a key already keeps one partition for a batch (`options.md`, table of the builder settings).

### 1.2 Bytes for a received record

512 B value, five headers, all header values read. MEASURED, `GC.GetTotalAllocatedBytes`, all threads.

| Client and path | Bytes for a record | Runs |
|---|---:|---|
| Confluent 2.16.0, `byte[]` value | 1,740 and 1,752 | 2 of 54,000 records |
| Confluent 2.16.0, value copied into a rented array | 1,216 and 1,216 | 2 of 54,000 |
| Dekaf 1.36.1, `ConsumeRawBatchAsync`, value copied into a rented array | 592, 591, 594, 594 | 2 of 53,680 and 2 of 314,792 |

Six windows of 50,000 records inside the long Dekaf run: 589 to 601 B, so it is steady and not a start cost. The size of a fetch does not
change it: 1 MiB, 256 KiB, 64 KiB and 32 KiB for a partition gave 595 to 596 B. In an allocation trace the type named most was
`Dekaf.Serialization.Header[]` (1,126 times; the next Dekaf type 192). So what is left is probably one array of headers for each record (READ from the trace, not proven
with a run without headers).

Rule KFK-3 (guide, line 590): "if the raw path of Dekaf takes at least 500 B less". 1,216 - 594 = 622 B. The first half of the rule is met. The
second half, the failure tests, is part of task KN-6.

## 2. Which client first

| | Confluent.Kafka 2.16 (librdkafka) | Confluent.Kafka 4.x (Rust) | Dekaf 1.36.1 |
|---|---|---|---|
| State | Stable | Preview, other API, same package id, KIP-848 only, no musl | Stable, pure C# |
| Bytes for a record | 1,216 | not measured | 594 |
| Poll | One blocking thread, `Consume` for one record | poll like Java | `await foreach` over batches of one partition |
| Revoke | Synchronous callback inside `Consume` | not read | Asynchronous callback with commit, pause and seek |
| Brokers | Old ones too, Event Hubs | not read for Event Hubs | 4.0 to 4.4 tested; no Event Hubs (Wolverine's page) |
| Share groups | Preview in 2.x "will not go GA" | planned | there |

- Package page of 4.x: https://www.nuget.org/packages/Confluent.Kafka (README of 4.4.0-beta.1).
- "The current preview support for share consumer in librdkafka and Python 2.x will not go GA": https://github.com/confluentinc/librdkafka/issues/5441
- Wolverine 7 uses Dekaf, needs Kafka 4.0 and lost Event Hubs: https://raw.githubusercontent.com/JasperFx/wolverine/main/docs/guide/messaging/transports/kafka.md

**Recommendation: Dekaf first.** It takes half of the bytes, its asynchronous revoke fits "wait for the group in flight, then commit", and a receiver on
Confluent 2.x would be written again for 4.x. The price: no broker before 4.0, no Event Hubs, a younger client with weekly releases. The
receiver talks to the client through one internal interface, so Confluent 4.x can follow when it is stable. This changes "Confluent comes first" in KFK-3.

## 3. What the user writes

```csharp
// Kafka
builder.Services.AddMessaging(messaging => messaging
    .ForService("shipping")
    .UseNpgsql(connectionString)
    .UseKafka("kafka:9092", kafka =>
    {
        kafka.Topics.Partitions = 12;          // for topics that this host creates
        kafka.Topics.ReplicationFactor = 3;    // default: what the broker uses
        kafka.Topics.Topic("orders.placed.v1", topic => { topic.Partitions = 24; topic.Retention = TimeSpan.FromDays(14); });
        kafka.Provisioning = Provisioning.CreateMissing;   // the default; also Verify and Off
        kafka.ConfigureConsumer = consumer => consumer.UseTls();
    })
    .SendsTo("payment.take-payment")
    .AddHandlers(typeof(Program).Assembly));

// NATS: the same handlers
builder.Services.AddMessaging(messaging => messaging
    .ForService("shipping")
    .UseNpgsql(connectionString)
    .UseNats("nats://nats:4222", nats => { nats.Streams.Replicas = 3; nats.Streams.MaxAge = TimeSpan.FromDays(14); })
    .AddHandlers(typeof(Program).Assembly));

public sealed class ShipOrder : IHandle<OrderPlaced> { /* unchanged from RabbitMQ */ }
```

## 4. Names and topology

| Purpose | RabbitMQ today | Kafka | NATS |
|---|---|---|---|
| Event `orders.placed.v1` | fanout exchange | topic `orders.placed.v1` | subject `orders.placed.v1` in stream `orders` (subjects `orders.>`) |
| Handler `ShipOrder` of `shipping` | queue `shipping.ship-order` | consumer group `shipping.ship-order`, subscribed to its message topics and to topic `shipping.ship-order` | durable `shipping_ship-order` on each stream it reads |
| `Send("shipping.ship-order")` | default exchange | topic `shipping.ship-order` | subject `shipping.ship-order` in stream `shipping` |
| Repeat of a failed message | broker, delayed | a scheduled row, then topic `shipping.ship-order` | `Nak` with a delay |
| Dead letters | `shipping.ship-order.dead-letters` | topic of that name, one partition, `retention.ms=-1` | subject `dead-letters.shipping.ship-order` in stream `dead-letters`, no age limit |

The stream of a subject is its first part. Every host computes the same name and the same subjects, so the first one that starts can create it. A stream that
already captures the subject, whatever its name, is used as it is: NATS refuses two streams with overlapping subjects.

Details that are easy to get wrong:

- Kafka keeps records seven days by default. A dead-letter topic with the default would delete dead letters.
- `auto.offset.reset=earliest` is the only default that loses nothing. A new handler on an old topic then gets its whole history. `[Handler(StartFrom = ...)]` is the way out.
- Never raise the number of partitions of an existing topic: keys would move. Only report it.
- Names of topics allow letters, digits, `.`, `_`, `-` and 249 characters.
- Kafka: partitions are the limit of parallel work for a group, and the broker's default is usually 1.

## 5. Moving a failed message on (KN-5)

One statement, one round trip, one commit. `$1` message id, `$2` consumer id, `$3` id of the repeat, `$4` delay, `$5`-`$11` the other columns.

```sql
WITH marker AS (
    INSERT INTO outbox.inbox_messages (message_id, consumer_id)
    VALUES ($1, $2)
    ON CONFLICT DO NOTHING
    RETURNING 1)
INSERT INTO outbox.scheduled_messages
    (id, due_at, type_id, content_format, content_encoding, correlation_id, traceparent, content, metadata)
SELECT $3, statement_timestamp() + $4, $5, $6, $7, $8, $9, $10, $11 FROM marker;
```

- No row from `marker`: an earlier delivery did it. Nothing is written and the offset may pass.
- At the limit the row goes into the outbox instead, for the dead-letter topic, and `Faulted<T>` is a further row of the same transaction.
- `$11` holds `queue` = `shipping.ship-order` (metadata version 3), `messageId` = id of the repeat and the headers `x-attempt`, `x-first-message-id`, `x-first-topic`, `x-first-partition`, `x-first-offset`. The application's headers are copied.
- Id of the repeat: as `GroupProcessor.FaultId` (48 time bits of the first id, then a hash) with the domain text `princz.repeat.v1`, over first id, queue and attempt.
- Delay: 1, 2, 4, 8, 16 s, at most 30 s, as `RetryMinimum` and `RetryMaximum` on RabbitMQ. The scheduled table holds it, so there is **one** topic for repeats. MassTransit 9.2 makes one topic for each interval, Wolverine too.
- An unreadable body or an unknown name has no marker and no type: the receiver sends the bytes as they came to the dead-letter topic with its own producer, waits for the acknowledgement, then lets the offset pass. A crash between repeats the dead letter with the same headers.

## 6. The Kafka receiver (KN-6)

```
internal interface IPartitionedClient : IAsyncDisposable      // one implementation at first: Dekaf
{
    IAsyncEnumerable<RawBatch> ReadAsync(CancellationToken ct);
    void Pause(TopicPartition partition);   void Resume(TopicPartition partition);   void Seek(TopicPartition partition, long offset);
    ValueTask CommitAsync(ReadOnlyMemory<TopicPartitionOffset> next, CancellationToken ct);
}
```

- **Reader:** one loop reads batches of one partition, copies each value into a rented array and puts it into the queue of its partition. It never waits for a handler, so `max.poll.interval` cannot pass.
- **Lanes:** `Concurrency` workers. A worker takes a partition that has messages and no group in flight, and at most `GroupSize` of them, through `GroupProcessor`. The database work stays one round trip for a group.
- **Offsets:** marker and effects commit in PostgreSQL first. Then the finished prefix of the partition is handed to a committer with one request in flight; the next request carries the newest offset of every partition. The lane does not wait for it. A crash between gives a repeat, and its marker skips it.
- **Limits:** bytes and messages for a partition. Full: `Pause`. Half empty: `Resume`. All partitions together share `MaxBufferedBytes`.
- **Database away:** pause all, keep what is in memory, count nothing. Same backoff as RabbitMQ.
- **Revoked:** take no new group of it, wait for the running one (at most the rebalance timeout less 10 s), commit its prefix inside the callback, drop the queue. **Lost:** commit nothing, drop the queue. A group that still commits in the database meets the marker of the new owner: one effect.
- **Stop:** pause, wait for the lanes, commit, `CloseAsync`.

## 7. The NATS receiver (KN-7)

- Durable pull consumer: explicit acknowledgement, `MaxDeliver=-1`, `AckWait` 2 min, `MaxAckPending=-1` (each host limits itself with `MaxMsgs` and `MaxBytes` of its pull; the server's default of 1,000 is shared by all hosts of the durable).
- After the commit: plain `Ack` for each message. A lost one leads to a repeat that the marker skips.
- Failure: `Nak` with the delay of section 5. The server holds it; no row is written. `NumDelivered` counts also deliveries that a stop or a crash ended, so it decides **only after a failed run**: failed and `NumDelivered >= limit` means dead letter. A healthy message can never become one.
- `NumDelivered >= limit + 3`: the process died with it three times more. Dead letter without a run.
- Dead letter: marker and outbox row for `dead-letters.<queue>` in one transaction (the statement of section 5 with the outbox table), then `AckTerminate`. No stream for advisories: they are sent once and are lost without a listener, and with `MaxDeliver=-1` the server never gives up a message.
- Long group or database away: `AckProgress` for each message held, when half of `AckWait` has passed. Nothing new is pulled.
- Bodies as `NatsMemoryOwner<byte>`, so they come from the pool of the client.

## 8. Comparison

| | Here, after the tasks | MassTransit 9.2/9.3 rider | MassTransit 8 rider | Wolverine 7.4 |
|---|---|---|---|---|
| Kafka client | Dekaf | Confluent 2.x | Confluent 2.x | Dekaf |
| Failed message by default | repeated, then a dead letter | dropped | dropped | dead-letter table, or a topic when asked for |
| Delay between repeats | rows, one topic | one topic for each interval | none | one topic for each interval |
| Marker, effects and events in one transaction | yes | EF Core outbox on a topic endpoint since 9.1 | no | inbox insert first, then the handler's transaction |
| Work lost at a crash | open group | up to 5,000 messages or 1 min of checkpoints come again | the same | depends on the commit mode |
| Create topics | on by default | `CreateIfMissing` for each topic | the same | `AutoProvision()` |
| NATS | yes | no package found | no | yes |
| NATS dead letter without settings | yes | - | - | terminated and lost |

MassTransit: https://masstransit.massient.com/configuration/transports/kafka . Wolverine NATS: https://raw.githubusercontent.com/JasperFx/wolverine/main/docs/guide/messaging/transports/nats.md
NATS advisories: https://docs.nats.io/learn/monitoring/advisories-and-events.md
