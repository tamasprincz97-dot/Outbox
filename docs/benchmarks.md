# Benchmarks

The main producer comparison covers **one, three, and five events per database transaction**. The inbox comparison measures first and duplicate deliveries at four payload sizes. Use the bulk results for workloads that actually commit 100 events at a time.

## Producer · business transactions

Measured on 2026-12-02 with .NET 10 on Windows and PostgreSQL 17 in Docker. PostgreSQL had `fsync` and `synchronous_commit` enabled. Each configuration runs five samples of 40 transactions after a timed warm-up. The input is seeded alphanumeric application JSON at exactly 512, 8,192, or 65,536 bytes.

### What the Array writer does

`OutboxWriterMode.Array` is the default plain Npgsql writer. It binds typed PostgreSQL arrays for the pending rows, such as an array of IDs and an array of payloads. An `INSERT … SELECT … FROM UNNEST(…)` expands the parameters into individual outbox rows on the caller's transaction. The application chooses how many events to stage per commit. The dispatcher has its own setting for how many committed rows it claims. See the [SQL definitions](../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs) and [writer options](configuration.md#writer-and-dispatcher-settings).

The Wolverine (6.59.1) row uses the caller-transaction storage API with envelopes prepared by the comparison harness. MassTransit (8.5.12) uses the EF Core bus outbox and its scoped publishing pipeline. These save paths include different work and store different envelopes.

![Producer throughput and memory allocated per message for five events per commit at three payload sizes. Exact values appear in the table.](images/benchmark-producer-payload-sizes.png)

The thin marks below the throughput bars span the five observed samples. Each cell lists **messages per second · 95th-percentile transaction time in milliseconds · memory allocated per message**. The rate and allocation are medians across the samples. The reported transaction time is the median of the five sample p95 values.

| Application JSON | Events per commit | Princz · Array writer | Wolverine · storage API | MassTransit · EF bus outbox |
| ---: | ---: | ---: | ---: | ---: |
| 512 B | 1 | 348 · 3.73 · 2.0 KB | 195 · 6.59 · 10.3 KB | 199 · 7.50 · 114.5 KB |
| 512 B | 3 | 498 · 7.70 · 664 B | 635 · 6.64 · 8.1 KB | 190 · 24.83 · 60.5 KB |
| 512 B | 5 | 868 · 8.29 · 394 B | 686 · 9.60 · 7.8 KB | 1,068 · 6.04 · 50.6 KB |
| 8,192 B | 1 | 84 · 21.78 · 2.0 KB | 101 · 18.17 · 33.3 KB | 107 · 57.91 · 130.0 KB |
| 8,192 B | 3 | 238 · 51.34 · 656 B | 220 · 53.59 · 31.2 KB | 493 · 8.87 · 76.0 KB |
| 8,192 B | 5 | 482 · 16.16 · 384 B | 482 · 20.42 · 30.9 KB | 333 · 23.45 · 66.1 KB |
| 65,536 B | 1 | 156 · 14.07 · 1.9 KB | 35 · 114.77 · 205.3 KB | 44 · 30.54 · 245.1 KB |
| 65,536 B | 3 | 103 · 78.59 · 635 B | 63 · 94.17 · 203.2 KB | 135 · 91.24 · 191.0 KB |
| 65,536 B | 5 | 87 · 136.54 · 381 B | 111 · 112.43 · 202.9 KB | 128 · 51.07 · 181.3 KB |

Timing varied across samples on the shared workstation. At 8,192 B and five events per commit, the observed throughput ranges were 421–509 messages/s for Princz.Outbox, 236–522 messages/s for Wolverine, and 46–362 messages/s for MassTransit. Use the [producer samples](performance/data/business-events-2026-12-02/producer-samples.json) for the observed spread and the [run metadata](performance/data/business-events-2026-12-02/environment.json) for versions and checks.

## Consumer · inbox processing

Measured on 2026-12-02. Both consumers run through MassTransit's in-process transport and commit inbox state to PostgreSQL. Each size runs in a fresh process with five samples of 40 first deliveries and 40 duplicates per configuration. The harness delivers one message at a time. A producer committing five events still creates five deliveries, each with its own inbox transaction in these consumer paths. Its handler counts invocations so the test can verify that the first delivery reaches it and the duplicate skips it. The payload sizes describe the application JSON before the transport envelope.

![First-delivery throughput and memory allocated per delivery for the two inbox paths at four payload sizes. Exact values appear in the table.](images/benchmark-inbox-payload-sizes.png)

The thin marks below the throughput bars show the sample spread. Each cell lists **deliveries per second · memory allocated per delivery**, using the median of the five samples.

| Application JSON | Princz first | MassTransit first | Princz duplicate | MassTransit duplicate |
| ---: | ---: | ---: | ---: | ---: |
| 512 B | 166 · 23.7 KB | 18 · 303.3 KB | 390 · 23.8 KB | 74 · 131.8 KB |
| 8,192 B | 176 · 62.2 KB | 11 · 348.4 KB | 304 · 62.2 KB | 49 · 173.5 KB |
| 65,536 B | 137 · 349.7 KB | 14 · 645.9 KB | 250 · 349.5 KB | 52 · 463.0 KB |
| 131,072 B | 134 · 678.3 KB | 15 · 959.6 KB | 247 · 676.8 KB | 57 · 788.1 KB |

These cells include transport handoff, the consume pipeline, and inbox state. A real handler adds its own business work and can exercise different kinds of data. Timing varied across samples on the shared workstation. See the [inbox samples](performance/data/business-events-2026-12-02/inbox-samples.json) for sample-level timing and allocation, or the [older 468-byte run](performance/unmeasured-items-results-2026-11-27.md#48-r8-the-inbox-lane-u14) for the separate direct repository measurement.

For the cost of decoding alone, a [codec-only run](performance/stack-native-codec-evaluation-2026-11-04.md#nino-tested-but-no-reason-to-add-a-production-dependency-yet) measured 16,448 B of managed allocation per message for an event with 8,192 text characters and about 262 KB for 131,072 characters. Most of it came from creating the decoded string and event object.

## RabbitMQ delivery · committed row to receiver

Measured on 2026-11-11. The outbox rows were committed before the timer started. The receiver checked message IDs and payloads, and the harness checked that dispatch completed. Each result uses three samples of ten operations with one message per batch.

| Configuration | 512 B messages/s (min–max) | 8,192 B messages/s (min–max) |
| --- | ---: | ---: |
| Princz dispatcher · up to 64 in flight | 463 (462–463) | 410 (406–417) |
| Wolverine · confirmed in-memory flush | 573 (564–585) | 544 (540–557) |
| Wolverine · confirmed durability pass | 186 (177–189) | 186 (177–189) |
| MassTransit · EF bus outbox delivery | 138 (137–143) | 159 (159–161) |

The measurement covers delivery to a receiver and the completion path. For processing of first deliveries and duplicates, use the inbox results. See the [full broker report](performance/comparison-2026-11-11.md#broker-lane-stored-rows-to-a-consumer) for sample ranges, other configurations, and bulk delivery.

## Guarantees by scenario

| Scenario | Durable write or completion | Broker acceptance | Ordering and duplicates |
| --- | --- | --- | --- |
| Producer · Princz Array, Wolverine storage API, MassTransit EF bus outbox | A caller-transaction storage path with PostgreSQL `fsync` and `synchronous_commit` on. The harness checks that commit persists the expected data and rollback or disposal leaves no outgoing rows. | The clock ends at the database commit. | Dispatch and receiver order are outside the workload. |
| RabbitMQ · Princz dispatcher | Claims rows under PostgreSQL row locks and commits recorded outcomes after publishing. | Tracks publisher confirms for persistent publishes. | Concurrent publishes and retry lanes can reorder deliveries. A crash before the outcome commit can cause a repeat publish. |
| RabbitMQ · Wolverine confirmed flush | Sends outgoing messages already in memory after the producer commit, then deletes the completed rows. | Confirms and mandatory routing are enabled in the measured mode. | The flush sends one envelope at a time. This run checks receipt and completion. |
| RabbitMQ · Wolverine confirmed durability pass | Reads persisted envelopes and removes completed rows. Wolverine coordinates this pass with a store lock. | Confirms and mandatory routing are enabled in the measured mode. | The pass sends one envelope at a time. This run checks receipt and completion. |
| RabbitMQ · MassTransit EF bus outbox | The native delivery service completes its stored outbox state. The harness polls PostgreSQL for completion. | Confirms are enabled on the RabbitMQ host used by the comparison. | The receiver checks the expected IDs and payloads. Application-wide ordering and replay behavior require separate tests. |
| RabbitMQ · Wolverine unconfirmed flush (historical variant) | Completes the persisted outbox after sending from memory. | The sender returns before a broker confirmation. | A transport failure can occur after the sender reports success. |
| RabbitMQ · asynchronous dispatch commit (historical variants) | Producer commits remain durable. A PostgreSQL crash can forget recent dispatch outcomes and make their rows eligible again. | Delivery acknowledgement follows the chosen publisher configuration. | Consumers can see a repeat after recovery. |
| Inbox · Princz and MassTransit consumer pipelines | First delivery commits inbox state. Reusing the message ID exercises the retained deduplication marker. | The comparison uses MassTransit's in-process transport. | The harness verifies one handler invocation for the first delivery and zero for the duplicate. It processes one delivery at a time. |

A publisher confirm records broker acceptance under the configured durability policy. The receiver's application transaction is a later milestone. The timed broker lanes check arrival and completion. They exercise neither crash recovery nor ordering across competing workers. See the [delivery guarantees](delivery-guarantees.md) for what happens after a failed publish or commit, and the [benchmark configurations](../benchmarks/Outbox.Comparisons/README.md#how-the-comparison-stands) for unconfirmed and asynchronous-commit variants.

## Bulk operations · 100 events per commit

Use this 2026-11-11 run to evaluate explicit bulk workloads such as a file import or bulk order submission. These are historical results from a different run than the 1–5 event transactions above.

| Producer configuration | 512 B messages/s | 8,192 B messages/s |
| --- | ---: | ---: |
| Princz · Array writer | 41,557 | 9,576 |
| Wolverine · native batched publish | 29,053 | 8,749 |
| Wolverine · storage API | 28,932 | 8,967 |
| MassTransit · EF bus outbox | 7,833 | 4,313 |
| CAP · storage API | 2,463 | 1,893 |
| SlimMessageBus · PostgreSQL storage | 2,379 | 1,888 |

See the [full bulk producer report](performance/comparison-2026-11-11.md#producer-lane-what-a-business-transaction-pays) for allocation, other writers, and sample ranges. The CAP and SlimMessageBus rows exercise their producer storage paths.

## Larger payloads · 64 KiB to 1 MiB

These runs exercise the Princz dispatcher or the underlying RabbitMQ client. Use their numbers to reason about larger-payload costs at those boundaries. The producer comparison above uses a PostgreSQL write and commit boundary.

| Payload | Workload | Result |
| ---: | --- | --- |
| 65,536 B | RabbitMQ client with confirms, 16 in flight | 2,259 messages/s with the copying overload, 2,402 when passing a body owner. The observed ranges overlap. |
| 131,072 B | Princz dispatcher through RabbitMQ, batch of 100, four in flight | 2,721 B of managed allocation per message at the median across five processes, with a range of 1,056–4,438 B. |
| 1,048,576 B | RabbitMQ client with confirms, 16 in flight | 169 messages/s with the copying overload, 197 when passing a body owner. Each measured arm sent 256 messages. |

See the [dispatch allocation study](performance/experiments-2026-11-08.md#e8-allocations-when-dispatching-large-payloads) for the 128 KiB result and [the RabbitMQ client study](performance/data/unmeasured-items-2026-11-27/appendix-micro.md#r6-e16-body-owner) for confirmation timing, allocation, and sample ranges. For large producer transactions, the [Array and COPY test](performance/copy-commandpool-comparison-2026-11-04.md#copy-batch-size-entropy-and-larger-payloads) also measures batches of 100 with 131,072 repeated text characters.

## Reproduce the workloads

Use the [comparison harness setup](../benchmarks/Outbox.Comparisons/README.md#run) to start a disposable PostgreSQL instance. The harness truncates its benchmark schemas between samples. These producer and inbox configurations need PostgreSQL only. The historical RabbitMQ delivery lane also needs a broker.

Run from the repository root with the .NET 10 SDK.

```bash
OUTBOX_COMPARISON_LIBRARIES=PrinczArray,Wolverine,MassTransit \
OUTBOX_COMPARISON_PRODUCER_PAYLOADS=512,8192,65536 \
OUTBOX_COMPARISON_PRODUCER_BATCH_SIZES=1,3,5 \
  dotnet run --project benchmarks/Outbox.Comparisons -c Release -- \
  --samples 5 --iterations 40 --output artifacts/benchmarks/producer

for size in 512 8192 65536 131072; do
  OUTBOX_COMPARISON_LIBRARIES=Princz-consumer-inmemory,MassTransit-consumer-inmemory \
  OUTBOX_COMPARISON_INBOX_PAYLOAD_BYTES=$size \
    dotnet run --project benchmarks/Outbox.Comparisons -c Release -- \
    --inbox --samples 5 --iterations 40 --output "artifacts/benchmarks/inbox-$size"
done
```

Read the emitted `environment.json` alongside the samples. The allocation figures use the runtime's process-wide managed allocation counter. They cover the measured client and runtime work. The [harness also has a retained-memory diagnostic](../benchmarks/Outbox.Comparisons/README.md#retained-memory-diagnostic).
