# Outbox performance first pass

The first local pass measured four standalone workloads and two end-to-end workloads. In both end-to-end runs, the producer committed several thousand messages per second while one serial inbox consumer completed hundreds. Start the next pass by varying consumer concurrency and Kafka offset commit cadence at matched offered loads.

## What changed

- The benchmark harnesses accept exact payload targets from 512 B to 16 KiB. The codec grid covers 512 B, 1, 2, 4, 8, 12 and 16 KiB. Matched codec comparisons record both the target size and actual bytes for each format.
- The end-to-end runner uses the production Npgsql writer, dispatcher, broker publishers and inbox. It verifies every expected ID in the processed outbox, inbox marker and business table. It submits the RabbitMQ ack or commits the Kafka offset after the PostgreSQL inbox and business transaction commits.
- Applications can supply generated `JsonSerializerContext` instances at startup for their own classes and structs. The samples use generated metadata, including Billing's legacy JSON reader for MessagePack storage. The existing resolver or reflection fallback can still handle other types. [Registration and fallback](../guide.md#source-generated-json-contracts)
- The benchmark project includes a pooled FIFO lock adapted from ProtoPromise and a PostgreSQL UUID ordering probe. The production send lock stays on `SemaphoreSlim`.
- The manual GitHub Actions workflow compares allocations against a baseline on the same runner. The report treats hosted-runner timings as diagnostic. [Allocation workflow](../../.github/workflows/benchmark-allocations.yml)

## First local results

These are Windows runs against local Docker services on .NET 10.0.15. Standalone rows report the median of three samples. End-to-end rows are one run each with 100 warmup messages, 1,000 measured messages, producer batches of 100, a publish window of 16, one consumer and synchronous PostgreSQL commits.

| Workload | Throughput | Additional result |
| --- | ---: | --- |
| RabbitMQ publisher, 8 KiB JSON, parallelism 16 | 7,102 msg/s | Batch p95 27.59 ms at 100 messages. |
| Kafka publisher, parallelism 16, full consumer decode | 10,154 msg/s MessagePack · 11,740 msg/s JSON | Same logical event, with a 4,096 B MessagePack body and a 4,101 B JSON body. |
| PostgreSQL claim through RabbitMQ, 8 KiB JSON, parallelism 16 | 4,843 msg/s PGLZ · 5,148 msg/s LZ4 | Throughput ranges overlapped. Mean stored body size was 2,854 B for PGLZ and 3,038 B for LZ4. Both sent plain JSON. |
| Durable PostgreSQL insert, 4 KiB MessagePack, batch of 100 | 12,351 msg/s Batch · 10,739 Array · 11,759 COPY | Batch had the lowest measured allocations. Batch and COPY throughput ranges overlapped. |
| End to end, RabbitMQ, 8 KiB generated JSON | 4,808 messages/s to producer commit · 471 business commits/s | Insert-to-business p95 1.83 s. |
| End to end, Kafka, 4 KiB MessagePack | 6,543 messages/s to producer commit · 344 business commits/s | Insert-to-business p95 2.69 s. |

Both end-to-end runs verified all 1,000 measured IDs. Their latency includes draining backlog. The two routes used different codecs, body sizes and acknowledgement boundaries.

The ProtoPromise lock port passed FIFO, cancellation and 1,000 release-race checks. With a yield inside the lock, the port beat `SemaphoreSlim`, and the existing benchmark-only `OwnSendLock` was faster than the port. The forced two-layer RabbitMQ publisher screen returned median rates of 8,402 msg/s for pooled `ValueTask` and 8,488 msg/s for `async Promise`, with overlapping sample ranges. PostgreSQL returned zero UUID ordering inversions across 4,096 distinct millisecond timestamps for ByteAether, Cysharp `ToGuid()` and Guid v7.

## Verification and next runs

- The 67 focused serialization tests and 35 allocation-report tests passed locally. The codec runner verified exact length and round trips at all seven sizes for both JSON arms. Both end-to-end paths passed their 512 B and 16 KiB endpoint checks. The hosted allocation workflow awaits its first run.
- First, compare serial and concurrent inbox consumers and isolate Kafka's offset commit cadence, with offsets advancing only after the business commit.
- Then run paired Linux tests across the size range for Batch versus Array and COPY, PGLZ versus LZ4, and the pooled lock candidates on the native RabbitMQ workload. Keep UUID insert and index measurements separate from the ordering probe.

[Recorded benchmark samples](data/first-pass-2026-12-03) · [Benchmark plan and detailed results](benchmark-plan-message-sizes-2026-12-03.md) · [Comparison commands](../../benchmarks/Outbox.Comparisons/README.md#first-message-size-benchmarks) · [End-to-end commands](../../benchmarks/Outbox.EndToEnd/README.md) · [Original faster-variant reevaluation](faster-variant-reevaluation-2026-12-03.md)
