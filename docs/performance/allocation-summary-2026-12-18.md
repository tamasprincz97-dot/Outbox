# Allocation summary for 2026-12-18

The measurements used Princz.Outbox at `22891ae` in Release on a shared
Linux host running Ubuntu 24.04 under WSL2 and .NET 10.0.15. The end-to-end
harness used containerized PostgreSQL and brokers. The corrected report and
its evidence are pinned to PR #57's final revision.
[Full report](https://github.com/tamasprincz97-dot/Outbox/blob/7cd6b260a8216ce670b8be1bfb27be5163f91a18/docs/performance/allocation-trace-2026-12-18.md) ·
[Raw evidence](https://github.com/tamasprincz97-dot/Outbox/tree/7cd6b260a8216ce670b8be1bfb27be5163f91a18/docs/performance/data/alloc-trace-2026-12-18)

[2026-12-22 follow-up](ef-2026-12-22.md): save interceptor and alternating EF inbox pairs with tracked, SQL and empty handlers.
Rank 10 is done: [inbox claims with a lock-wait limit](inbox-lock-wait-2026-12-22.md).

## Limits

- Whole-process totals come from runtime counters. Allocation ticks attribute
  sampled bytes to stacks, and each tick includes bytes allocated since the
  previous tick. The estimates for individual code locations are directional.
  One was about 16 times too high and another was about three times too low.
- Most end-to-end settings ran once. Actual rates and consumer lag varied.
  Async allocations can change when more operations wait or when a pool misses.
  Async continuations can also lose the stack that identifies the caller.
- The end-to-end harness includes the producer, dispatcher, consumer and payload
  validation in its process total. The write, dispatch and inbox trace figures
  each use the message count for that stage.
- The JetStream trace and counts cover different windows. The first RabbitMQ
  and AMQP 1.0 runs ended with exit code 134. Those windows are diagnostic
  evidence only.
- The shared host and the failed durable latency screens limit the conclusions
  to allocation. The measurements establish neither speed nor capacity.

## Main results

- **EF inbox.** The whole process allocated 74,907 B per admitted message
  with `AddDbContextFactory` and 31,146 B with `AddPooledDbContextFactory`,
  58% less in this pair. There was one run per setting on RabbitMQ with
  8,192 B JSON and one tracked business row per delivery. Both runs failed
  the latency screen.
- **AMQP 1.0.** A direct probe at body sizes of 512 B and 8,192 B measured
  432 B to construct the message and the body size plus 392 B to encode it.
  One array inside AMQPNetLite accounts for most of the encode allocation.
  The probe covered construction and encoding.
- **RabbitMQ with the Npgsql inbox.** The sampled library-attributable work
  was about 1 to 1.5 KB per message, mostly in Npgsql. Treat this as an
  order-of-magnitude estimate.
- **Harness payload validation.** A model using one warm check per admitted
  message put this at about 78% of managed process allocation in the 8,192 B
  RabbitMQ runs with the Npgsql inbox. With the EF inbox it was 21.9% with the
  ordinary factory and 52.7% with the pooled factory. These runs predate the
  harness's `payloadValidation` counter.

## EF inbox pooling

Both settings offered 140,000 messages at 2,000 per second to eight consumers.
Both admitted every offer with zero duplicate deliveries. Each handler saved
one tracked business row. Each setting ran once and failed the 100 ms durable
latency screen.

| Factory | Whole process, B per admitted message | Backlog at the end of the window |
|---|---:|---:|
| `AddDbContextFactory` | 74,907.33 | 40,658 |
| `AddPooledDbContextFactory` | 31,145.53 | 1,789 |

Pooling reuses the context instance between deliveries. A dedicated inbox
context, whether pooled or built per delivery, has its own transaction. A plain
MassTransit consumer behind `InboxFilter<T>` that saves through another context
can commit a business row before the delivery fails and then write it again
on redelivery. The shared scoped context keeps that consumer's writes with the
inbox marker. See [Pooled EF inbox context](options.md#pooled-ef-inbox-context)
for registration and lease requirements.

## Ranked opportunities

Ranks are retained from section 2.2 of the full report. File and line references
are for `22891ae`. PR #58 moves some of the lines. Measured values come from
a paired run, direct probe or microbenchmark. Sampled values direct further
investigation. Estimates come from the static trace.
[Measured revision](https://github.com/tamasprincz97-dot/Outbox/tree/22891ae59d3d9d3aa13085ebcc82908a10f0f948)

| Rank | Opportunity and location at `22891ae` | Allocation observed or estimated | Basis | Next step |
|---:|---|---|---|---|
| 1 | EF inbox context, `EFCoreInboxServiceCollectionExtensions.cs:44` | 74,907 to 31,146 B per admitted message for the whole process in the paired run | Measured | Use a pooled factory for a dedicated context that is safe to reuse. |
| 2 | AMQP 1.0 encode buffer, `RabbitMqAmqp10OutboxPublisher.cs:570` | 904 B at 512 B and 8,584 B at 8,192 B per encode | Measured | The array belongs to AMQPNetLite, and RabbitMQ.AMQP.Client has no hook to replace it (checked 1.4.1 to 1.6.0), so a fix has to be made upstream. |
| 3 | Confluent payload copy, `KafkaDelivery.cs:201` | 1,020 B for lengths from 900 to 1,100 B, 1,217 B for rotating lengths and 8,396 B for large varying lengths in N24. Equal lengths cost 0 B in that test. | Measured | Evaluate a client API accepting a slice, or evaluate Dekaf for that workload. |
| 5 | Npgsql inbox claim boxes, `NpgsqlInboxInsert.cs:46` | 368 to 627 B per consumed message at inbox batch 1 | Sampled | Measure grouped claims through `InboxBatchConsumer<T>` where the transport supports it. |
| 6 | Inbox pooled-box misses, `InboxProcessor.cs:99` and other pooled inbox methods | 72 to 139 B per consumed message on RabbitMQ and AMQP 1.0 and 737 to 752 B on Kafka and Dekaf in this harness | Sampled | Instrument box creations and misses before changing the internal builders. |
| 7 | Npgsql read-buffer refill boxes, `NpgsqlOutboxStore.cs:235` | 73 to 97 B per row at 8 KB and about 1 B at 512 B, in full batches of 100 | Sampled | Measure a larger dispatch read buffer and its retained memory per connection. |
| 8 | Traceparent parsing and links, `TraceParentUtf8.cs:35` and `OutboxDispatcher.cs:356` | About 208 B per traced row plus 856 B per batch with a recording listener | Measured | Evaluate caching the last parsed traceparent. Keep links available to samplers at span creation. |
| 9 | Payload writer growth, `NpgsqlArrayWriteBuffer.cs:16` | 2 to 65 B per produced message from 2 to 19 samples per arm | Sampled | Record request sizes, returned capacities and pool misses before choosing a writer change. |
| 10 | Inbox lock-wait commands, `NpgsqlInboxInsert.cs:75` and `:97` | About 2.9 to 3.5 KB per claim with a lock-wait timeout | Estimate | Evaluate pooling the commands or combining the read and set. |
| 11 | Npgsql batch writer insert list, `NpgsqlBatchWriteBuffer.cs:102` | About 1,500 to 1,700 B per message for Batch writer units above 1,024 messages | Estimate | Evaluate trimming the list to 1,024 entries. |
| 12 | MassTransit and Wolverine publisher boxes, `MassTransitOutboxPublisher.cs:20` and `WolverineOutboxPublisher.cs:22` | About 250 to 320 B per runtime box-cache miss | Estimate | Evaluate the shared pooled builder for those publishers. |
| 13 | JSON writer switch, `SystemTextJsonOutboxSerializer.cs:134` | 136 B per switch between serializer instances on one thread | Estimate | Evaluate resetting one thread-local writer or keeping two slots. |
| 14 | Backlog sampling token source and timer, `OutboxBackgroundService.cs:181` | About 384 B per backlog query, every 5 to 10 seconds | Estimate | Evaluate resetting one linked source per poll run. |

## Not measured

- Repeated EF inbox comparisons in alternating order on a quiet host, or
  an EF inbox commit with raw SQL or an empty handler to isolate the commit
  from the tracked business row.
- Kafka at 512 B, isolated AMQP 1.0 link and delivery objects, or a JetStream
  run with trace and counts aligned.
- Inbox box creation and miss rates, payload writer rent sizes and pool misses,
  allocation sampling with `AllocationSampled`, or a RabbitMQ payload-size
  comparison at equal consumer lag.
- Partly filled dispatch batches, inbox batches above one, the EF Core writer
  and save interceptor, or the Split storage layout.
- End-to-end MassTransit and Wolverine publishers. The dispatcher's batch span
  was measured with one listener. Other tracing listeners and opt-in dispatch
  paths such as claim-with-save, batch publishing and zero copy still need
  measurements. The writer comparison included one COPY arm.
- Idle poll and wake costs, periodic paths such as cleanup and backlog sampling,
  or error paths. In-process coverage was limited and did not isolate Npgsql
  or EF Core reads and saves, most enqueue settings, full inbox handling or
  health checks.
