# Dekaf as the Kafka client for `Princz.Outbox.Transport.Kafka`

Evaluated on 2026-11-15. The question: should `KafkaOutboxPublisher` move from Confluent.Kafka 2.16.0 (librdkafka) to [Dekaf](https://github.com/thomhurst/Dekaf), a Kafka client written in C#?

**Verdict: not now.** Dekaf's API fits the publisher better than Confluent's, but the library is too young for the delivery path of an at-least-once library, and nothing measured shows a gain for the outbox's workload. The owner has not decided; the proposed next step is at the end.

Nothing in the library, tests or harnesses changed in that session. On 2026-11-16 the owner chose a separate opt-in package over the harness-local publisher proposed at the end; see [the plan](../superpowers/plans/2026-11-16-kafka-dekaf-transport.md), which also corrects two findings below: the delivery-handler call can stall with a linger of 0, and a value over 1 MiB ends as an `ArgumentOutOfRangeException`. This file was recovered from that session's transcript, where it had stayed uncommitted.

## What was examined

- Our side: `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs` and `KafkaDelivery.cs`, and the Kafka paragraphs of `docs/performance/options.md` and `release-notes.md`.
- Dekaf 1.29.0, commit `c03199d`: the README, the docs site, the NuGet package and the source of `src/Dekaf/Producer`.
- A probe (console app, .NET 10, Dekaf 1.29.0 and Confluent.Kafka 2.16.0) against one `apache/kafka:4.4.0` KRaft node with broker auto-create off, on the shared cloud VM.

Each finding below says where it comes from: **probe** (run and seen), **source** (read, not run) or **vendor** (Dekaf's own published numbers).

## Where Dekaf fits better

| Finding | Evidence |
| --- | --- |
| `ReadOnlyMemory<byte>` is a built-in value type. The value is serialized into producer-owned memory before the call returns, so the exact-length array copy in `KafkaMessageScratch` goes away. That copy is the "not measured" allocation in `options.md`. | source (`PendingAppend.cs` holds `PooledMemory` for key and value) |
| `ProduceAsync` returns a pooled `ValueTask<RecordMetadata>` per record. It would replace `KafkaDeliveryWaiter` and the poll-thread callback. | source, probe |
| Cancelling after the record was appended throws `OperationCanceledException` and the record is still written. That is our `Unavailable` case. | probe (offsets 1 → 3 around the cancelled produce), source (`KafkaProducer.cs:847-866`) |
| One 5 KB record among five 200 B records, on a topic with `max.message.bytes=3000`: only the large one failed, with `MessageTooLarge`. The client splits the batch. With librdkafka the whole batch fails and we retry through `PublishAloneAsync`. | probe |
| A record over `MaxRequestSize` (1 MiB default) fails at once with `ProduceException`, code `MessageTooLarge`, not retriable. | probe |
| After `docker pause`, a produce failed at the delivery timeout (6.3 s for a 6 s timeout) with `KafkaTimeoutException`, `TimeoutKind=Delivery`. After unpause the same producer published in 1 ms. | probe |
| Idempotence sequence errors (`OutOfOrderSequenceNumber`, `InvalidProducerEpoch`, `UnknownProducerId`) are recovered inside the client by an epoch bump. Our `Generation` replacement after a fatal error may become unnecessary. | source (`BrokerSender.cs:52-90`, `KafkaProducer.cs:7290-7320`) |
| `LingerMs` defaults to 0. librdkafka's 5 ms default is what the `-linger0` comparison rows price. | source |
| No native dependency, targets `net10.0`, MIT. Defaults are acks=all and idempotence on, as ours. | package |

## What adoption would cost

| Cost | Evidence |
| --- | --- |
| Breaking public API. The constructor takes Confluent's `ProducerConfig` and `KafkaOutboxPublisherOptions.OnError` takes Confluent's `Error`. Both types change, and librdkafka configuration strings stop working. | our code |
| `Classify` must be rebuilt. A missing topic and a delivery timeout carried no error code, only the exception type and `TimeoutKind`. | probe |
| A missing topic fails only after `MaxBlockMs`, as a `ProduceException` without a code ("Failed to fetch metadata for topic ... within max.block.ms"). The default is 60 s, above our 30 s `PublishBatchTimeout`, so the publisher would have to set it. librdkafka reports `UnknownTopicOrPart`. | probe (4.0 s with `MaxBlock` 4 s) |
| Header values are referenced, not copied, while a produce waits for buffer space. Our per-thread header arrays (`message-id`, `correlation-id`, `traceparent`) would have to belong to each in-flight message. | source (`PendingAppend.cs` holds `Header[]`; `Header` wraps `ReadOnlyMemory<byte>`) |
| If the host listens to Dekaf's `ActivitySource` and the send is sampled, Dekaf appends its own `traceparent` header next to the stored one we forward. | source (`KafkaProducer.cs:2440-2475`) |
| The produce response's per-record errors are not used, so a batch-level rejection other than size likely reaches every record of the batch. `PublishAloneAsync` stays. There is no records-per-batch setting, so the isolated path needs a gate (one produce at a time) to get single-record batches. | source (no use of `RecordErrors` outside the protocol messages) |
| `BufferMemory` is auto-sized from a process-wide budget of 40% of available memory, with 1 MB batch arenas. The publisher would set it explicitly. The footprint is not measured. | source (`ProducerOptions.cs`) |
| `RequestTimeoutMs` defaults to 15 s and `CloseTimeoutMs` to 30 s. Both need a look against our deadlines. | source |

## Maturity

| | Dekaf | Confluent.Kafka |
| --- | --- | --- |
| Age | 10 months (first commit 2026-01-21) | Many years |
| NuGet downloads | 187 thousand | 291 million |
| Maintainers | One, with a large share of agent-authored commits: 4,332 commits, 1,186 branches, 49 releases | Confluent |
| Releases | 1.29.0 on the day of this evaluation; a README edit bumped a minor version | Slow, stable |
| GitHub | 98 stars, 7 forks | — |
| Tested brokers | Kafka 4.0.2, 4.1.2, 4.2.1, 4.3.1, 4.4.0 | Broad |

The broker range matters most for a library: users bring their own clusters, and Dekaf's feature-support page says its protocol minima "do not extend Dekaf's tested broker range to older Kafka releases". The produce codec starts at request version 3.

Dekaf also ships its own outbox packages (`Dekaf.Outbox`, with EF Core and DynamoDB extensions).

## Performance

Not measured in a way that decides anything. The VM is shared and noisy.

- **Vendor:** the stress-test page (last updated 2026-09-06) reports 1.3× the throughput at acks=all on one broker, about half the CPU per message, and 0 to 1 B/msg against 1.26 KB/msg for Confluent. Those lanes await 1 message in 1,000, use 1,000 B messages, pin cores and keep broker logs on tmpfs.
- **Probe, our shape:** every message awaited, 16 in flight, 1 KiB value, acks=all, idempotent, one partition, 40,000 messages after 5,000 warm-up.

| Run | Confluent msg/s | Dekaf msg/s |
| --- | --- | --- |
| linger 0, three headers allocated per message | 12,837 | 8,031 |
| linger 0, no headers, round 1 | 15,843 | 13,626 |
| linger 0, no headers, round 2 | 13,928 | 17,779 |
| linger 5 ms, three headers allocated per message | 2,493 | 2,514 |

The order of the two clients flips between runs, so this is noise.

- **Allocation, probe:** Dekaf's awaited path allocated 21 to 32 B/msg with no headers or one shared `Headers` instance. With a new `Headers` and a 36-byte id array per message it was about 680 B/msg, which is the probe's own allocation. The Confluent figure (688 to 1,016 B/msg) is a naive caller with a `TaskCompletionSource`, a `Message` and a `Headers` per message. Our publisher already avoids those, so the gap for us is the payload copy only.
- The research appendix already notes that Confluent's 1.26 KB/msg stayed in Gen0, and advises measuring GC before chasing bytes.

## Not run or checked

- No benchmark on a quiet machine, and no end-to-end run through the dispatcher.
- Sequence-error recovery, the header-reuse hazard and the duplicate `traceparent` are read from source only.
- Kafka 3.x, Redpanda, MSK, Confluent Cloud, Event Hubs, TLS and SASL were not tried.
- Dekaf's open issues were not reviewed.
- Memory footprint and thread use of a Dekaf producer alone were not measured (the probe process held both clients).

## Proposed next step

Add a harness-local Dekaf publisher (an `IOutboxBatchPublisher`, public API only) to `benchmarks/Outbox.Comparisons` with `Dekaf-confirmed-raw-p16`, `-batch-p16` and `-p64` rows beside the `Confluent.Kafka-confirmed-raw-*` rows. The owner runs them on the quiet machine. If Dekaf wins, ship it as a separate opt-in transport package and keep the Confluent one, so users on older brokers keep a tested path.

## State of the session

- Branch `ccr-7a1057dd-8kgwnh`. No commit, no push, no pull request.
- The probe container `outbox-dekaf-probe` was removed. The image `apache/kafka:4.4.0` is now pulled.
- A shallow clone of Dekaf is at `/home/user/thomhurst/dekaf`, outside the project.
- The probe source is in the session scratchpad (`probe/Program.cs`), which does not survive the container. Its settings are listed above for a rebuild.
