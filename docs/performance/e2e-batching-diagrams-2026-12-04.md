# Outbox throughput and batching diagrams

December 4, 2026. Windows workstation with Docker Desktop, PostgreSQL, and durable inbox commits. These diagrams use the completed overnight runs and their reconciled artifacts. **Throughput** counts first business-handler entries. **Entry latency** starts when the producer observes its PostgreSQL commit. The handler's durable business commit and the broker settlement occur later. Each reported median uses five runs unless indicated otherwise. [Measurement boundary](../../README.md#end-to-end-benchmark-timing) · [Overnight evidence and scope](e2e-matrix-results-2026-12-04.md)

## Top 10 variants for 8 KiB bursts

The Full matrix offered 8,000 messages in each burst. Equivalent configurations repeated in different lanes appear once. The ranking uses median first-handler entries/s. [Full-matrix aggregates](data/e2e-matrix-2026-12-04/full-aggregate.csv)

| Control | Setting in the ranking |
| --- | --- |
| PostgreSQL inbox and payload | Direct Npgsql, 8 KiB source-generated JSON |
| Outbox layout and writer | SingleTable and Array, except rank 9 with Split and COPY |
| Outbox completion | MarkProcessed in every arm |
| Producer, dispatcher and inbox durability | Synchronous PostgreSQL commits on a shared data source |
| Npgsql tuning | No dedicated dispatch data source or `No Reset On Close` |
| Scheduling and barriers | In-process wake signal with polling fallback. LISTEN/NOTIFY and WAL watching were outside this matrix. |
| Outbox fast paths | `CommitWithInsert`, `ClaimWithSave`, and publisher batch mode were off |

```mermaid
xychart-beta horizontal
    title "8 KiB Full matrix bursts"
    x-axis ["1 AMQP 1.0, 8 × 16", "2 AMQP 0.9.1, 8 × 16", "3 Kafka, 8 × 16", "4 JetStream, 8 × 16", "5 AMQP 1.0, 16 × 1", "6 AMQP 0.9.1, 16 × 1", "7 JetStream, 16 × 1", "8 Kafka, 16 × 1", "9 AMQP 0.9.1 Split/COPY, 8 × 1", "10 AMQP 1.0, 8 × 1"]
    y-axis "First entries/s" 0 --> 8500
    bar [7738, 7554, 6821, 4773, 4002, 3970, 3403, 2913, 2682, 2679]
```

| Rank | Variant | Workers × inbox cap | Median entries/s | Run range | Median entry p99 |
| ---: | --- | ---: | ---: | ---: | ---: |
| 1 | RabbitMQ AMQP 1.0 | 8 × 16 | 7,738 | 7,491–7,822 | 604 ms |
| 2 | RabbitMQ AMQP 0.9.1 | 8 × 16 | 7,554 | 7,382–7,722 | 882 ms |
| 3 | Kafka with Confluent | 8 × 16 | 6,821 | 6,740–6,895 | 897 ms |
| 4 | NATS JetStream | 8 × 16 | 4,773 | 4,684–4,831 | 1,379 ms |
| 5 | RabbitMQ AMQP 1.0 | 16 × 1 | 4,002 | 3,899–4,051 | 1,486 ms |
| 6 | RabbitMQ AMQP 0.9.1 | 16 × 1 | 3,970 | 3,934–4,008 | 1,582 ms |
| 7 | NATS JetStream | 16 × 1 | 3,403 | 2,290–3,406 | 1,861 ms |
| 8 | Kafka with Confluent | 16 × 1 | 2,913 | 2,186–2,936 | 2,513 ms |
| 9 | RabbitMQ AMQP 0.9.1, Split + COPY | 8 × 1 | 2,682 | 1,909–2,720 | 2,669 ms |
| 10 | RabbitMQ AMQP 1.0 | 8 × 1 | 2,679 | 1,808–2,699 | 2,630 ms |

The two leading RabbitMQ variants have overlapping run ranges. The larger differences are between inbox caps 1 and 16 within those transports. The run ranges show observed variation on this host.

## The three batch sizes

```mermaid
flowchart LR
    P["Producer save<br/>100 business events and outbox rows per transaction<br/>Four producer workers"]
    D["Dispatcher batch<br/>Up to 100 outbox rows per claim and outcome save<br/>Four overlapping batches, up to 16 publishes each"]
    I["Inbox work<br/>For example 8 × 16<br/>Eight workers, up to 16 deliveries per transaction"]
    P --> D --> I
```

The chart uses the historical Full matrix settings. The follow-up `RabbitBatching` profile models one business operation per producer commit and supports 1, 3, 5, or 10 events per operation. It defaults to five. The dispatcher may still claim up to 100 rows accumulated across several producer commits. A cap of 16 produces smaller inbox groups whenever fewer deliveries are ready.

## RabbitMQ inbox batching and dispatcher concurrency

This separate matrix used 60,000 messages per run, RabbitMQ AMQP 0.9.1, a classic queue, direct Npgsql, eight workers, and 8 KiB JSON. Each category lists dispatcher batches × inbox cap. Bars show burst throughput. The line shows entries/s inside the 3,000 messages/s offer window. [RabbitMQ aggregates](data/e2e-matrix-2026-12-04/rabbit-aggregate.csv)

```mermaid
xychart-beta
    title "RabbitMQ burst and paced runs"
    x-axis ["1 × 1", "4 × 1", "1 × 16", "4 × 16"]
    y-axis "First entries/s" 0 --> 7000
    bar [2723, 2754, 4023, 6459]
    line [2781, 2623, 2996, 2995]
```

With cap 16, four dispatcher batches increased the burst median by about 61%. Mean transaction size rose from 4.1 to 14.1 messages at burst and from 4.0 to 4.2 at 3,000 offered/s. The paced runs were almost equal by first-entry rate, while their median entry p99 was 28 ms with one dispatcher batch and 44 ms with four. The worst run p99 for each configuration reached 544 ms and 380 ms, respectively. [Fixed-rate follow-up](e2e-paced-batching-follow-up-2026-12-04.md#rabbitmq-comparison)

## RabbitMQ publisher variants in the longer burst

These are the separate publisher-comparison arms from the 60,000-message RabbitMQ matrix. All ran with four dispatcher batches and inbox cap 16. The shared-connection control uses the classic queue. The quorum arm uses the single-node broker in this screen. [RabbitMQ aggregates](data/e2e-matrix-2026-12-04/rabbit-aggregate.csv)

```mermaid
xychart-beta horizontal
    title "RabbitMQ publisher lane, 60,000-message bursts"
    x-axis ["Dedicated publisher connection", "Shared connection control", "One publisher channel", "Quorum queue"]
    y-axis "First entries/s" 0 --> 8500
    bar [7757, 6458, 6262, 4977]
```

The **7,757/s** result belongs to this publisher lane. The five dedicated-connection rounds spanned 6,225–7,945/s. The five shared-connection rounds spanned 4,555–7,373/s. At 3,000 offered/s both delivered approximately 2,995 first entries/s inside the window.

## Kafka offset batching and the replay window

In the 30,000-message Kafka offset comparison, the Confluent consumer used a directly assigned partition, one worker, and 4 KiB MessagePack. At 250 offered/s, both settings sustained about 250 entries/s. The table shows the median of the five per-run p99 values for each boundary. Settlement is confirmed when the Kafka offset commit returns. [Kafka aggregates](data/e2e-matrix-2026-12-04/kafka-aggregate.csv) · [Raw report fields](../../benchmarks/Outbox.EndToEnd/BenchmarkReport.cs)

| Offset commit cadence | Producer commit → first handler p99 | Business commit → confirmed settlement p99 |
| --- | ---: | ---: |
| Every record | 240 ms | 0.7 ms |
| Up to 16 records or 100 ms | 189 ms | 109 ms |

```mermaid
sequenceDiagram
    participant K as Kafka
    participant W as Inbox worker
    participant D as PostgreSQL
    K->>W: Deliver record at partition offset n
    W->>D: Claim inbox marker and apply business write
    D-->>W: Commit marker and business write
    Note over W,K: Until the offset commit succeeds, a restart may redeliver the record
    W->>W: Advance the durable frontier for this partition
    W->>K: Commit next offset at count or age threshold
    K-->>W: Offset commit returns
```

The count-or-age policy commits the next offset only through the durably processed prefix of each partition. If a durable record is redelivered before settlement, its inbox marker suppresses the repeated business effect. The 100 ms threshold controls when a commit is attempted. Settlement also includes the broker response and time already spent processing a received group. [Kafka harness consumer](../../benchmarks/Outbox.EndToEnd/Broker.Kafka.cs) · [Kafka attempt ledger](data/e2e-follow-up-2026-12-04/kafka-attempts.csv)
