# Outbox end-to-end performance research and benchmark plan

4 December 2026

## Decision

Measure sustained throughput from a successful producer business transaction to the first entry into inbox consumer business code. Carry the RabbitMQ sweep's eight-worker, up-to-16-delivery inbox configuration with four dispatcher batches into a controlled comparison. For Kafka, test offset commit cadence with inbox transactions and partition ownership held fixed. These experiments take priority over further producer writer, serializer, and send-lock tuning.

The research branch is **codex/outbox-e2e-performance-research**. The first review used `cb30523`; the benchmark implementation is based on the later `core-review-fixes` at `7f14d14`. PR #28 at 8599cf4 provides the benchmark archive. The sibling branch at f6ce56e provides the first-pass harness and measurements. Four initial read-only Claude Opus 5.5 reviews at medium effort covered PostgreSQL and EF, messaging, benchmark design, and the changes in the selected code baseline. [PR #28](https://github.com/tamasprincz97-dot/Outbox/pull/28) · [Benchmark archive](https://github.com/tamasprincz97-dot/Outbox/tree/8599cf453b69349b7c8a8b58b4e6557873d6bb79/docs/performance/session-data-2026-12-03) · [First-pass harness](https://github.com/tamasprincz97-dot/Outbox/tree/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.EndToEnd)

## Implementation status

The pushed `core-review-fixes` baseline at `7f14d14` includes the batch inbox API and the original burst harness. The research worktree builds on it with first-handler-entry timing, a real business write inside the producer transaction, fixed-rate bounded pacing, and an end-to-end harness for RabbitMQ 0.9.1, RabbitMQ AMQP 1.0, Kafka Confluent, Kafka Dekaf, and JetStream. It supports four inbox modes and PostgreSQL layout and writer options. Kafka has explicit offset cadence and an ordered per-partition mode. The reproducible matrix records the exact cases, artifact paths, build provenance, and verdict for each arm. [Original pushed runner](https://github.com/tamasprincz97-dot/Outbox/tree/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd) · [Expanded runner and commands](../../benchmarks/Outbox.EndToEnd/README.md)

The two fresh EGM reviews of the 01:31 sweep identified a changing producer arrival rate, an endpoint later than handler entry, a shared EF context risk, and an insufficient proof of redelivery. The implementation uses one monotonic clock, captures the first handler with a compare-and-set, tracks attempts and durable effects separately, creates one EF scope per delivery group, and runs an explicit redelivery control after durable commit. The matrix stages the comparisons instead of crossing every offered rate, payload size, broker, and storage option at once. The numeric p99 budget is optional and supplied by the caller when a target is known.

### Implementation verification

The Release harness passed on Windows with .NET 10.0.15 and the repository's disposable Docker services. Use the run IDs under `benchmarks/Outbox.EndToEnd/bin/matrix` to open the exact manifests, raw per-message JSON, logs, and summaries.

| Run | Result | Run ID |
| --- | --- | --- |
| Final smoke | 6/6 passed. Five broker redelivery probes, four inbox modes, durable ID reconciliation, an already committed duplicate, a repeated fresh inbox ID in one group, and a deferred producer commit failure all passed. | `20261204T005432Z-smoke-cf48a8c273284b89a2e0ab6d81c90413` |
| Full configuration matrix | 81/81 passed on the final build. 30 broker screen, 5 batch inbox, 40 inbox-storage, and 6 producer-layout/writer arms, with 256 measured messages and 32 warmup messages per arm. | `20261204T005835Z-full-ab70edc5fc394493999928327f900921` |
| RabbitMQ paced screen | 24/24 valid arms, 5 of 16 paced arms met the provisional 250 ms budget and backlog screen. | `20261204T005447Z-rabbit-19e19a06ea1247cc998623314ed590f7` |
| Kafka paced screen | 15/15 valid arms, 2 of 10 paced arms met the same screen. | `20261204T005523Z-kafka-0d35a805409940b8ad85c96b9f3d4889` |

A separately induced one-second drain timeout exited with a failure and preserved 629 observed handler-entry samples. At shutdown it reported 2,371 committed IDs still awaiting their first handler entry and 2,372 awaiting settlement. A bounded overload probe offered 600 messages, admitted 10, explicitly dropped 590 before commit, and verified all 10 durable effects. Controlled broker redelivery exercises the post-commit, pre-settlement replay path. The crash and consumer rebalance cases need the intended deployment topology.

In the matched RabbitMQ 8 KiB screen at 1,500 offered msg/s, both inbox-cap-16 arms reached 1,500 first entries/s. Commit-to-first-handler p99 was 29.8 ms with one dispatcher batch and 38.1 ms with four in that single round. At 3,000 offered msg/s, both reached 2,750 first entries/s and fell outside the backlog screen. The large burst advantage did not show up at those matched loads. For Kafka at 250 offered msg/s, committing offsets every 16 deliveries reduced p99 from 258.6 ms to 210.3 ms with one worker and partition, while both missed the backlog screen. At 600 offered msg/s, the ordered four- and eight-partition arms both reached 600 first entries/s and stayed under the p99 budget. Their first-half backlog growth kept the overall verdict outside the screen. These short single-round Windows observations identify comparisons to repeat on a quiet dedicated Linux host.

## Existing evidence

The first pass ran on Windows against local Docker services using .NET 10.0.15 and Workstation GC. Each E2E row is one run with 100 warmup messages, 1,000 measured messages, producer batches of 100, a publish window of 16, one serial inbox consumer, and synchronous PostgreSQL commits.

| E2E route | Producer messages committed per second | Inbox business commits per second | Insert-to-business commit p95 | Insert-to-business commit p99 |
| --- | ---: | ---: | ---: | ---: |
| RabbitMQ, 8 KiB generated JSON | 4,808 | 471 | 1.83 s | 1.91 s |
| Kafka, 4 KiB MessagePack | 6,543 | 344 | 2.69 s | 2.82 s |

Both runs verified all measured IDs against the processed outbox, inbox marker, and business table. The producer filled the pipeline much faster than the serial receiver drained it. The reported percentiles therefore include backlog from the burst. The clock starts before the producer creates its transaction and ends after the inbox processing call returns. The RabbitMQ and Kafka rows use different payloads, codecs, and settlement boundaries, so each row is evidence for its own configuration. [First-pass summary](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/docs/performance/first-pass-summary-2026-12-03.md#first-local-results) · [Raw reports](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/docs/performance/data/first-pass-2026-12-03/end-to-end-reports.json) · [Timing and reporting](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.EndToEnd/Program.cs#L125-L187)

The standalone screens establish useful scale for this workload. RabbitMQ publishing at 8 KiB reached 7,102 msg/s. PostgreSQL claim through RabbitMQ reached 4,843 msg/s with PGLZ and 5,148 msg/s with LZ4, with overlapping throughput ranges. Durable Batch writer inserts reached 12,351 msg/s at 4 KiB and 100 messages per commit, with overlapping ranges for Batch and COPY. The forced RabbitMQ publisher screen also reported overlapping pooled ValueTask and async Promise ranges. Together these observations favor testing the receiver first. [Standalone and lock results](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/docs/performance/first-pass-summary-2026-12-03.md#first-local-results)

## Windows sweep on 4 December 2026

The sweep started at 01:07:16 CET on `core-review-fixes` at `7f14d14`. The user-provided transcript matched the saved sweep log for the run header, all 14 result lines, and all 14 WAL summaries. The first launch picked up the WSL Bash shim and failed before starting the sweep. Running Git for Windows Bash directly completed both rounds. Each round visited the seven arms in the same order. The serial arms used one producer and 5,000 measured messages. The tuned arms used four producers and 20,000 measured messages. Every arm warmed up with 500 messages. All 14 arms returned a result and therefore passed the harness's durable ID reconciliation. Each reported zero observed duplicates through its last first-time acknowledgement. [Sweep definition and report extraction](https://github.com/tamasprincz97-dot/Outbox/blob/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd/sweep.sh#L26-L61) · [Database verification](https://github.com/tamasprincz97-dot/Outbox/blob/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd/Program.cs#L253-L277)

| Route and settings | Producer commit rate, msg/s | Business commit rate, msg/s | Insert-to-business p95, s | PostgreSQL WAL syncs |
| --- | ---: | ---: | ---: | ---: |
| RabbitMQ 8 KiB, 1×1 inbox, 1 dispatcher batch | 5,426–5,784 | 522–530 | 8.151–8.654 | 5,611–5,626 |
| RabbitMQ 8 KiB, 16×1 inbox, 4 dispatcher batches | 9,334–9,492 | 3,779–3,781 | 3.638–3.659 | 4,714–4,751 |
| RabbitMQ 8 KiB, 8×16 inbox, 1 dispatcher batch | 12,075–12,242 | 4,002–4,090 | 3.545–3.594 | 2,947–2,999 |
| RabbitMQ 8 KiB, 8×16 inbox, 4 dispatcher batches | 9,598–10,931 | 7,002–7,500 | 1.327–1.375 | 1,143–1,424 |
| RabbitMQ 1 KiB, 8×16 inbox, 4 dispatcher batches | 51,937–57,824 | 10,335–10,339 | 1.540–1.594 | 1,236–1,336 |
| Kafka 4 KiB, 1×1 inbox, 1 dispatcher batch | 9,635–9,758 | 392–416 | 11.148–11.757 | 5,620–5,626 |
| Kafka 4 KiB, 8×16 inbox, 4 dispatcher batches | 16,709–18,840 | 7,376–7,854 | 1.699–1.829 | 723–805 |

Ranges span the two runs for each arm. Inbox settings show workers × maximum deliveries per transaction. RabbitMQ used generated JSON and Kafka used MessagePack on a single partition with replication factor one. PostgreSQL had fsync and synchronous commits enabled. WAL counters apply to the whole disposable PostgreSQL cluster over the arm, including setup and warmup. The business rate divides the measured cohort by elapsed time from the start of producing to the final business commit. The p95 starts before the producer transaction. Both describe the burst-and-drain workload. [Harness defaults and report fields](https://github.com/tamasprincz97-dot/Outbox/blob/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd/Program.cs#L167-L207)

- **RabbitMQ dispatcher concurrency is the strongest lead.** The 8 KiB 8×16 pair held the producer settings, inbox workers, transaction cap, and prefetch fixed. Raising dispatcher batches from 1 to 4 increased business commit rate by **75–83%** and lowered insert-to-business p95 by **61–63%** in the two paired rounds. WAL syncs fell by **53–61%** while reported WAL volume stayed at about 198–199 MiB per arm. The inbox insert statements imply about **4.1 deliveries per claim** at one dispatcher batch and **13.8–15.8** at four. Workers fill a group from deliveries currently available in the queue. A better-fed queue is a plausible explanation to test by recording actual group-size distributions alongside dispatcher, claim, and commit spans. [RabbitMQ grouping and acknowledgements](https://github.com/tamasprincz97-dot/Outbox/blob/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd/Broker.cs#L62-L89)
- **Keep the 1 KiB case as a load-shape control.** The smaller RabbitMQ event improved business commit rate by **38–48%** within matched rounds, while the producer committed about **5.3–5.4×** faster and p95 rose by about **16%**. The different burst arrival rates give the inbox different queueing conditions. A paced comparison at the same offered rate can tell whether the smaller payload improves latency under the same load.
- **Kafka's combined configuration merits a controlled follow-up.** The tuned arm reached **18.8–18.9×** the serial business commit rate, with more producers, more dispatcher batches, concurrent inbox transactions, batched claims, and one offset commit per polled group. The consumer advances the offset after all groups in that poll finish. Concurrent processing within the single assigned partition can complete out of order. Use this row as a candidate for workloads that permit that behavior. An offset-only and an ordered partition-scaling experiment are still needed. [Kafka consumer loop](https://github.com/tamasprincz97-dot/Outbox/blob/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd/Broker.cs#L132-L166)

**Next run.** On quiet Linux, compare RabbitMQ 8 KiB with `ConcurrentBatches` 1 and 4 crossed with inbox batch caps 1 and 16. Hold eight consumers, prefetch 256, four producers, producer batch 100, publish window 16, dispatcher batch size 100, and the same payload and database settings across the four cells. Use 20,000 measured messages and 500 warmup messages for a matched burst reproduction, followed by matched offered-rate runs with first-handler-entry timing. Alternate or randomize arm order and collect at least five pairs for a timing decision. Record actual inbox transaction sizes, WAL syncs, producer commit rate, first-entry p99, business commit rate, and durable reconciliation. For the Kafka offset-only screen, keep one partition, one worker, and one transaction per delivery, and compare synchronous per-message commits with post-commit offset storage and a bounded commit interval. Defer default changes until the timed and recovery comparisons are complete. [Existing E2E options](https://github.com/tamasprincz97-dot/Outbox/blob/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd/README.md#outbox-to-inbox-benchmark)

### Independent rerun at 01:31 CET

The new transcript repeats the original 01:07 run and adds two rounds started at 01:31:43 CET on the same `7f14d14` configuration. All 14 new arms completed, verified durable IDs, and reported zero observed duplicates through the final first-time settlement. They are additional burst observations. In the 8 KiB RabbitMQ 8×16 pair, increasing dispatcher batches raised business commit throughput from 3,953 to 7,510 msg/s and from 4,114 to 7,034 msg/s in the two new rounds. Across all four rounds, the gain was **71–90%**, WAL sync counts fell **52–61%**, and average deliveries per claim were about **4.0–4.1** with one dispatcher batch and **13.2–15.8** with four. The faster receiving arm also had a lower producer commit rate, so these rows exercise different arrival shapes.

The 1 KiB RabbitMQ tuned cell held at **10,319–10,344 msg/s** across all four rounds while producer rate varied from about 52,000 to 59,500 msg/s. That makes it a useful controlled capacity anchor. The tuned Kafka 4 KiB configuration reached 7,714–7,818 msg/s in the new rounds. Its producer, dispatcher, inbox, and settlement changes still need isolated comparisons under paced input.

## Expanded Windows E2E screen on 4 December 2026

The expanded screen reused the `7f14d14` Release runner on Windows 10.0.26200, .NET 10.0.15, Server GC, and local Docker on a Ryzen 9 9900X (12 physical cores, 24 logical processors). All 38 arms verified 8,000 measured IDs each, after 500 warmup messages. The 304,000 measured deliveries recorded zero observed duplicates through each last first-time acknowledgement. Each configuration ran once. Treat differences as candidates for replication, particularly where the gap is small.

The baseline here uses JSON on both routes, four producer workers, 100 messages per producer commit, a publish window of 16, four concurrent dispatcher batches, eight inbox workers, up to 16 deliveries per inbox transaction, and RabbitMQ prefetch 256. We derived the commit-to-business-commit percentiles by subtracting each message's producer transaction time from that same message's insert-to-business-commit time. This uses the client-observed producer commit timestamp. All 38 runs had zero negative samples. The endpoint remains the inbox business commit. First handler entry and a paced offered rate remain separate measurements to add. [Per-message fields](https://github.com/tamasprincz97-dot/Outbox/blob/7f14d14cb3d137e6bf1f5617937087e8d76f6538/benchmarks/Outbox.EndToEnd/Program.cs#L167-L172)

### Payload-size curve

| JSON body | RabbitMQ business commits/s | RabbitMQ commit-to-business p95, ms | Kafka business commits/s | Kafka commit-to-business p95, ms |
| --- | ---: | ---: | ---: | ---: |
| 512 B | 9,824 | 676.9 | 8,411 | 809.1 |
| 1 KiB | 9,687 | 661.1 | 8,293 | 802.4 |
| 2 KiB | 8,775 | 566.9 | 7,373 | 791.6 |
| 4 KiB | 8,123 | 472.5 | 6,621 | 801.4 |
| 8 KiB | 6,366 | 576.9 | 6,288 | 703.0 |
| 12 KiB | 5,006 | 635.7 | 5,229 | 695.7 |
| 16 KiB | 3,923 | 869.2 | 4,619 | 799.6 |

Both rates drop as messages grow. RabbitMQ led the smaller cells and Kafka led the two largest cells in this particular setup. At 8 KiB the business rate was within 1.3%. RabbitMQ used a durable queue and per-delivery manual acks. Kafka used one partition and replica with a synchronous offset commit per polled group. Evaluate durability, ordering, and recovery under production-like topology before using the crossover to choose a broker.

### Inbox worker count at 8 KiB

| Workers, inbox cap 16 | RabbitMQ business commits/s | RabbitMQ commit-to-business p95, ms | Kafka business commits/s | Kafka commit-to-business p95, ms |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 1,778 | 3,685.4 | 1,654 | 4,082.0 |
| 4 | 4,962 | 881.1 | 3,128 | 1,328.5 |
| 8 | 6,366 | 576.9 | 6,288 | 703.0 |
| 16 | 5,996 | 535.0 | 6,655 | 624.2 |
| 32 | 5,314 | 511.7 | 6,170 | 673.4 |

Eight workers gave the highest RabbitMQ business rate and sixteen gave the highest Kafka rate in the screen. RabbitMQ's producer rate also fell from 9,725 msg/s at eight workers to 6,934 at thirty-two. A shorter queue can lower the observed burst p95 even while throughput falls. Use eight and sixteen in the next paced run and include thirty-two only if testing the cost of saturation. On Kafka the worker count sets both processing concurrency and the maximum polled group size. The offset-only experiment still needs an independent control.

### RabbitMQ options at 8 KiB

| Setting tested | Business commits/s | Commit-to-business p95, ms |
| --- | ---: | ---: |
| Baseline, 8 workers × 16, 4 dispatcher batches, window 16 | 6,366 | 576.9 |
| 1 dispatcher batch, inbox cap 16 | 3,806 | 1,463.7 |
| 1 dispatcher batch, inbox cap 1 | 2,600 | 2,415.2 |
| 4 dispatcher batches, inbox cap 1 | 2,448 | 2,514.4 |
| Prefetch 64 / 512 / 1,024 | 4,570 / 6,629 / 6,660 | 1,093.7 / 521.8 / 548.9 |
| Publisher channels 1 / 8 | 6,895 / 5,549 | 496.3 / 634.6 |
| Separate publisher connection | 6,746 | 449.4 |
| Publisher batch enabled | 6,735 | 487.5 |
| Claim-with-save enabled | 6,554 | 521.6 |
| Publish window 4 / 32 / 64 | 4,898 / 6,725 / 4,558 | 797.1 / 474.2 / 816.6 |
| Producer transaction of 1 / 10 messages | 1,486 / 3,888 | 10.9 / 83.9 |

The table's inbox-cap-1 cases change both dispatch concurrency and inbox cap relative to the reference where indicated. We repeated the four-cell interaction in two additional shuffled rounds at the same settings. All eight rechecks passed durable ID verification, with zero observed duplicates. Across the three rounds, four dispatcher batches improved the rate by **57–77%** at cap 16 (5,958–6,573 versus 3,708–3,806 msg/s). At cap 1, the rate was **1–6% lower** with four batches (2,399–2,448 versus 2,449–2,600 msg/s). That is consistent with dispatcher concurrency helping feed larger inbox groups. A Linux repeat with actual batch-size, pool, and WAL telemetry can test the mechanism. Prefetch 64 and publish windows 4 and 64 were weaker on this host. One publisher channel, a separate publisher connection, and window 32 are candidates to retest separately. The apparent gains from the remaining publisher switches are small enough to require paired repetitions.

The producer commit sizes of 1 and 10 had producer rates of 1,488 and 3,930 msg/s, close to the observed business rates. The 100-message arm produced 9,725 msg/s into a receiver doing 6,366 msg/s. Reproduce this at matched offered rates before choosing a producer batch size for a latency-sensitive workload.

## PostgreSQL and EF Core component results

These runs used the comparison harness built from `f6ce56e` and a dedicated database in the local benchmark PostgreSQL container. The EF and Npgsql inbox rows use the same PostgreSQL marker insert. The 8 KiB fixture labels the test configuration. The two repository calls themselves process the message ID, so payload size has little direct bearing on this lane. Each row has five samples of 150 first-delivery and duplicate pairs. The figures are medians across samples. [Repository comparison](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.Comparisons/OperationComparisons.cs#L343-L427)

| Inbox operation | Npgsql ops/s | EF Core ops/s | Npgsql p95, ms | EF Core p95, ms |
| --- | ---: | ---: | ---: | ---: |
| First-delivery marker and commit | 682 | 647 | 1.680 | 1.679 |
| Reject an already committed duplicate | 1,922 | 1,287 | 0.590 | 0.890 |

The first-delivery rate ranges overlap at 662–702 msg/s for Npgsql and 626–679 for EF Core. This lane reuses a context and scope and EF has no tracked business changes to save. Both first-delivery arms timed a durable marker commit. On a duplicate, direct Npgsql returns the answer while rollback and connection return complete in the background. The EF repository awaits transaction disposal. The larger duplicate-rate difference therefore measures different return boundaries. Track pool residency and completed rollbacks as well as duplicate return latency in a sustained workload. [Direct Npgsql duplicate path](../../Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs) · [EF Core duplicate path](../../Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs)

The outbox storage lane compared read and completion separately at 512 B, 2 KiB, 8 KiB, and 16 KiB, using batches of 1 and 100. The table shows median completion rates for batch 100 over three samples of 20 operations. The clock covers the completion operation on already-read rows. [Storage comparison definitions](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.Comparisons/OperationComparisons.cs#L55-L117)

| Encoded body | SingleTable mark | SingleTable delete | DeleteInline | Split mark | SingleTable mark, 64 KiB read buffer |
| --- | ---: | ---: | ---: | ---: | ---: |
| 512 B | 67,705 | 81,796 | 81,845 | 71,485 | 64,749 |
| 2 KiB | 67,023 | 41,037 | 69,298 | 71,645 | 68,729 |
| 8 KiB | 70,658 | 39,723 | 69,493 | 64,821 | 64,688 |
| 16 KiB | 60,483 | 34,807 | 64,862 | 63,789 | 62,584 |

Completion rates are messages per second at the storage boundary. At 512 B, delete and DeleteInline each reached about 1.21× the mark rate. At 8 KiB, SingleTable mark reached 1.78× the delete rate. The 16 KiB samples vary widely, so carry those arms into the longer storage-lifecycle test before comparing layouts. The larger read buffer belongs in a read-rate comparison. The completion table provides no evidence for raising it.

For the full storage comparison, use the same durable business UPSERT under direct Npgsql, EF Core with a context per delivery and tracked changes, EF Core with context pooling, and optionally EF Core with the same raw SQL. Match retry policy, scope lifetime, transaction count, and broker. Start with one delivery per transaction at one and eight workers. Add equivalent batched variants after the single-message paths agree on ordering and rollback behavior.

## RabbitMQ, Confluent Kafka, Dekaf, and JetStream dispatch results

The `f6ce56e` broker comparison starts with stored outbox rows and measures the PostgreSQL claim, confirmed publishing, outbox completion, and receipt by a consumer. The receiver verifies the message ID and body. The inbox handler and its commit sit beyond this boundary. Each cell has three samples of 20 operations at a batch of 100 and publish window 16. The medians below use 512 B, 4 KiB, and 16 KiB JSON. Kafka uses one topic partition and the same Confluent receiver in both producing-client arms, with `acks=all`, idempotence, and linger 0 on both producers. The JetStream receiver is an ordered consumer over file storage. These are one-node broker configurations, so treat persistence and recovery as separate results to establish. [Broker harness configuration](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.Comparisons/BrokerComparison.cs#L32-L108) · [Dekaf performance methodology](https://dekaf.tomlonghurst.dev/docs/performance/)

| Transport / dispatcher publish mode | 512 B msg/s | 4 KiB msg/s | 16 KiB msg/s |
| --- | ---: | ---: | ---: |
| RabbitMQ, per-message dispatch | 13,328 | 4,721 | 2,908 |
| RabbitMQ, publish batch | 13,153 | 6,795 | 3,983 |
| Confluent Kafka, per-message dispatch | 13,625 | 7,783 | 4,248 |
| Confluent Kafka, publish batch | 12,243 | 7,400 | 3,410 |
| Dekaf Kafka, per-message dispatch | 8,666 | 4,989 | 2,352 |
| Dekaf Kafka, publish batch | 11,170 | 6,766 | 4,114 |
| JetStream, per-message dispatch | 15,834 | 6,293 | 3,570 |
| JetStream, publish batch | 9,890 | 5,995 | 3,118 |

- **RabbitMQ publish batching** helped the 4 and 16 KiB dispatch cells by about **44% and 37%** over per-message dispatch. At 512 B the rate ranges overlapped. Recheck the larger-body candidates through the real inbox at matched load and during a broker stall.
- **Kafka client choice depends on publish mode.** Confluent led the per-message cells at all three sizes. Dekaf improved as the harness switched to batch and reached 4,114 msg/s at 16 KiB. That cell's range overlapped Confluent Kafka's batched range, and Confluent's per-message median was still 4,248 msg/s. Pair the best mode for each client in addition to the same-mode control on Linux, and hold the consumer, offset policy, partition count, and flush policy fixed.
- **JetStream's per-message arm led the 512 B dispatch cells.** Batch publishing produced 9,890 versus 15,834 msg/s in that cell and had a wider range. Carry the per-message arm into the full durable pull consumer comparison. In that run, use post-commit explicit acknowledgements and configure replication and disk sync to reflect the deployment's failure requirements. [JetStream delivery and storage](https://docs.nats.io/concepts/jetstream)

### RabbitMQ publisher options at 8 KiB

The publisher lane used the real dispatcher over an in-memory store and a common RabbitMQ receiver. It timed confirms and receipt for batches of 100 at window 16. Medians use three samples of 20 operations. Allocation per operation covers a batch of 100 and includes managed work in the process. [Publisher harness and boundaries](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.Comparisons/PublisherComparison.cs)

| RabbitMQ publisher | Median msg/s | Sample range, msg/s | Median allocated B/batch |
| --- | ---: | ---: | ---: |
| AMQP 0.9.1 per message | 9,355 | 9,039–9,987 | 91,493 |
| AMQP 0.9.1 per message, zero-copy option | 9,423 | 9,104–9,904 | 90,278 |
| AMQP 0.9.1 publish batch | 11,188 | 8,764–11,463 | 85,604 |
| AMQP 0.9.1 publish batch, zero-copy option | 11,061 | 10,725–11,319 | 87,536 |
| AMQP 1.0 per message | 12,793 | 12,473–14,025 | 1,157,822 |

AMQP 1.0 led the publisher lane in this screen and allocated about **13×** the managed bytes of AMQP 0.9.1 per-message publishing. The same-mode zero-copy rate ranges overlap heavily. Carry AMQP 1.0 forward as a separate candidate and measure sustained CPU, GC, and p99 with real PostgreSQL and inbox work before making a transport choice.

### Next full-path broker and storage matrix

Use the full matrix to compare the five implemented routes. The Kafka Dekaf arm shares the Confluent receiver, JetStream uses file storage and a durable pull consumer with explicit post-commit settlement, and both RabbitMQ protocols use the same receiver. Start with **512 B, 4 KiB, 8 KiB, and 16 KiB** and **one, eight, and sixteen inbox workers** on direct Npgsql. Replay the selected low-load and high-load cases through the equivalent EF Core workload. Compare the strongest cases under matched durability, ordering, and recovery. Keep the candidate sets small enough to run paired repetitions and record full per-message timing.

## Measurement contract

A message enters the cohort when its producer transaction commits both the business mutation and its outbox row. A message reaches the endpoint when its ID first enters the designated inbox business handler, after the deduplication claim succeeds. The existing runner supplies the outbox and inbox plumbing. Add a representative producer mutation to the same transaction so the measured path starts at a business commit.

| Measure | Definition |
| --- | --- |
| **Primary throughput** | Count distinct eligible message IDs whose first handler entry falls inside the steady-state observation window. Divide by the window duration. Use one designated consumer identity per route. For fan-out, report each consumer separately and define any aggregate explicitly. |
| **Commit-to-entry latency** | Handler-entry timestamp minus the producer commit timestamp for the same ID. Report p50, p95, and p99 for the measured commit cohort, including entries observed during drain. Report the count of IDs still pending at drain timeout alongside the distribution. |
| **Sustainable rate** | Highest tested offered rate at which admitted commits and first entries keep up, backlog levels out during the window, and p99 holds within the agreed latency budget. Compare backlog and latency in both halves of the window. |
| **Drain time** | Time from the last measured producer commit to the last first handler entry. Also report drain through durable business commit and through broker settlement. |
| **Durable outcome** | After drain or recovery, reconcile every committed producer ID with the intended business effect. Count unique first entries, handler attempts, dedup hits, durable business commits, and settlement independently. |

Capture the producer's commit completion at the database boundary when available. If the harness can observe only client-side commit completion, label that proxy and record negative deltas explicitly. A consumer on another path can observe a committed row before the producer sees the response. Prefer a shared monotonic clock for stages on one host. For separate hosts, report clock alignment uncertainty and use same-host durations for stages finer than that uncertainty.

Take the first-entry timestamp as the first instruction in the actual business delegate. The library's inbox handler histogram includes the handler and the commit. Record broker receive, decode end, pool wait, dedup claim end, handler end, database commit completion, and settlement as additional timestamps or spans. On the dispatch side, capture claim, send, confirm, and completion timings. A receipt can race with the publisher confirm, so interpret those spans by their own boundaries. Capture RabbitMQ ack submission and Kafka offset commit acknowledgement as the distinct settlement events they are. [Inbox processing and instrumentation](../../Princz.Outbox/Inbox/InboxProcessor.cs) · [Outbox metrics](../../Princz.Outbox/Telemetry/OutboxInstrumentation.cs)

## Baseline and comparison method

1. **Calibrate on dedicated Linux.** Use Release builds, verify Server GC, and keep PostgreSQL fsync and synchronous_commit enabled. Record the exact source SHA, runtime, CPU and CPU limits, virtualization, broker and database versions, RTT, topology, effective settings, and telemetry mode. Apply the repository's dedicated-host timing rules. [Benchmark rules](benchmark-rules.md)
2. **Reproduce the burst as a control, then pace the producer.** Start with a short capacity probe. Run at roughly 50%, 80%, 95%, and 110% of that reference and use the same absolute offered rates in both arms. Refine the upper bracket after screening. Record offered, admitted, and missed-schedule counts so producer backpressure stays visible. Reuse E6's pacing and drain pattern. [E6 open-loop benchmark](../../benchmarks/Experiments/e6-open-loop-latency/README.md)
3. **Start with 4 and 8 KiB.** Use the same logical event, codec, handler, transaction shape, and seed across paired arms. Record serialized body size, wire size, and stored size where relevant. Include a small producer transaction with one business mutation and one outbox event. Keep the 100-message producer batch as the historical burst control. Use 512 B and 16 KiB as follow-up bounds after the first screen. [Payload-size plan](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/docs/performance/benchmark-plan-message-sizes-2026-12-03.md)
4. **Measure noise before scoring changes.** Run A/A first, then at least five interleaved pairs on the same host for timing decisions. Aim for at least 10,000 measured first entries per steady-state run when estimating p99. Report the actual sample size and per-run ranges. Use longer windows for rarer events and tail percentiles. Collect heavyweight profiles in separate diagnostic runs.
5. **Verify the same delivery contract.** Keep durability, ordering requirements, handler work, and producer acceptance fixed within a comparison. Confirm all expected durable effects after drain. Treat loss, ordering violations, or unbounded backlog growth as a failed arm. Use disposable benchmark infrastructure. The existing E6 and sample-app runners reset their test data. [Sample benchmark behavior](../../benchmarks/Outbox.SampleApps/README.md)

## Prioritized experiments

### 1. Validate the first-handler metric under production-like load

The expanded E2E runner has committed producer business rows, first-entry timestamps, paced measurement windows, and ID reconciliation. Use the rollback, drain, and replay checks before collecting timing evidence. Measure the observer overhead with an instrumentation A/A check on the Linux host. This experiment is complete when the same configuration gives repeatable rates and the harness reconciles every measured ID. [Current runner reporting](../../benchmarks/Outbox.EndToEnd/BenchmarkReport.cs)

### 2. RabbitMQ inbox concurrency and prefetch

Start with 1, 4, and 16 handlers. Keep the current prefetch of 100 for the initial concurrency screen and keep publisher parallelism, queue type, routing, and manual acknowledgement behavior fixed. At the smallest promising worker count, sweep prefetch around the number of active handlers. Compare the production topology in a separate pass, with its configured queue durability and replication. Monitor unacked messages, consumer capacity, broker backlog, connection-pool occupancy, claim time, and commit time. Concurrent PostgreSQL work may hide round trips or share WAL flushes. Treat that as a hypothesis and check the WAL and wait data. [First-pass RabbitMQ receiver](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.EndToEnd/Broker.cs#L16-L57) · [RabbitMQ .NET client guide](https://www.rabbitmq.com/client-libraries/dotnet-api-guide) · [Quorum queues](https://www.rabbitmq.com/docs/quorum-queues)

Keep each acknowledgement individually tied to its committed inbox transaction in the initial arms. If the application requires ordering by business key, exercise multiple messages per key and a hot-key fixture. If one queue needs strict completion order, evaluate parallelism in the topology that preserves that requirement. Advance the smallest worker count with a repeatable goodput gain and stable p99 at matched load.

### 3. Kafka offset cadence and partition scaling

First reproduce the per-message synchronous Commit path. On one partition, compare it with post-commit StoreOffset and bounded periodic auto-commit, with automatic offset storage disabled. Screen intervals such as 100 ms and 1 s and measure the observed replay exposure in messages and time. A fixed per-message offset commit can delay the next consume call. The aggregate business-commit and acknowledged rates from the burst share nearly the same timing window, so instrument settlement per message to isolate its contribution. [First-pass Kafka receiver](https://github.com/tamasprincz97-dot/Outbox/blob/f6ce56e381da611d97e442d483a24050f7be5db9/benchmarks/Outbox.EndToEnd/Broker.cs#L63-L116) · [Confluent .NET offset guidance](https://docs.confluent.io/kafka-clients/dotnet/current/overview.html)

Next, use a subscribed consumer group and compare 1, 4, and 8 keyed partitions, first with serial work per partition. Advance only through the contiguous committed offset frontier for each partition. Keep key-to-partition ordering and include skewed key distributions. Test crash and rebalance with committed-but-unsettled deliveries and with an unsuccessful earlier offset. Reconcile durable effects, record time to resume steady-state throughput, and choose the shortest commit interval that provides the useful gain within the replay budget.

### 4. PostgreSQL inbox claim timeout on core-review-fixes

The new optional lock-wait timeout can add a read of lock_timeout, a conditional set before the dedup insert, and a restore after it. Compare disabled and enabled on an all-unique workload, then run duplicate bursts while a separate inbox transaction holds the marker. Add one representative database RTT after the initial local screen. Compare claim p99, statements per message, pool residency, lock waits, affected throughput, and fresh-message p99 while the blocked duplicate waits. [Npgsql inbox registration](../../Princz.Outbox.Persistence.Npgsql/Inbox/NpgsqlInboxServiceCollectionExtensions.cs) · [Claim implementation](../../Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs)

Choose the timeout as an operational control if it limits contention enough to justify its healthy-path cost. If the additional SQL dominates, evaluate a way to combine the read and conditional set while preserving the original timeout for subsequent handler SQL. Keep the conflict path's rollback and redelivery behavior in the timed and recovery fixtures. For EF, use a scope per concurrent delivery, verify the execution strategy configuration, and count retry attempts. [EF Core inbox processing](../../Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs)

### 5. Validate under realistic database age, handler work, and recovery

Repeat the winners against an empty inbox and an inbox preloaded to a representative retained row count. Measure across checkpoints and vacuum, with retention cleanup active and realistic replay patterns. Record claim p99 over time, WAL per durable business effect, WAL sync rates, pool waits, index and table size, and dead tuples. Add a real sample workflow through the application adapter, including a direct Npgsql arm and a pooled EF Core arm with equivalent business SQL and atomicity where feasible. Test the deployment topology, including separate producer and dispatcher processes if that is how the workload runs. [Sample application benchmark](../../benchmarks/Outbox.SampleApps/README.md) · [Existing EF and sample experiments](measurement-plan-2026-12-02.md#b17-the-ef-core-inbox-against-the-npgsql-repository-added-2026-12-02) · [PostgreSQL statistics](https://www.postgresql.org/docs/17/monitoring-stats.html)

On cb30523, a completed handler proceeds to commit even if the delivery token is canceled. The dispatcher also distinguishes a host stop from a publish deadline for retry accounting. Include graceful stop during inbox commit, hard stop after durable commit but before settlement, and publisher stall followed by restart. Track unique entries, business effects, replay volume, retry charges, and time for backlog to return to its prior level. Keep existing outbox publish-timeout and retention settings visible in the report. [Inbox commit behavior](../../Princz.Outbox/Inbox/InboxProcessor.cs) · [Dispatch stop and retry behavior](../../Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs)

## Follow-ups gated by the measurements

| Observed constraint | Next comparison |
| --- | --- |
| Durable inbox commits dominate after tuning concurrency | Test a small opt-in inbox microbatch against the best single-message transaction arm at the same offered load. Retain the marker and business effect in one transaction. Score batch deadline, lock duration, head-of-line delay, rollback amplification, and replay after one handler fails. Treat batch atomicity as a separate application contract. |
| Commit-to-claim dominates on the deployed topology | Compare poll and LISTEN/NOTIFY with producer and worker in separate processes, including idle arrivals and sustained load. If the fresh claim itself dominates, run the shipped SQL across cleanup, long stalls, and vacuum before testing a bounded ID scan. Prove progress for late lower-ID arrivals and replay. [Existing E5 and claim experiments](measurement-plan-2026-12-02.md#a10-the-shipped-autovacuum-reloptions-e5s-three-arms-added-2026-12-02) · [Wakeup research](https://github.com/tamasprincz97-dot/Outbox/blob/8599cf453b69349b7c8a8b58b4e6557873d6bb79/docs/performance/session-data-2026-12-03/research/wakeup.md) |
| The broker publish or confirm path dominates | Revisit publisher in-flight limits, RabbitMQ publish batching, and Kafka linger at equal offered load. Check confirmed delivery, tail latency, memory in flight, and duplicates during stalls. Add AMQP 1.0 or JetStream only where the deployed route warrants the comparison. [Existing publish and stall experiments](measurement-plan-2026-12-02.md#a2-the-rabbitmq-amqp-091-throughput-ceiling-at-batch-100) |
| CPU, allocations, serialization, or WAL dominate a measured stage | Profile that stage first. Then test generated JSON versus the existing codec on the same event, compression at realistic entropy, or the writer and completion modes against a sustained cleanup workload. Use BenchmarkDotNet for the isolated code path and the E2E harness to decide whether the isolated gain transfers. [BenchmarkDotNet diagnosers](https://benchmarkdotnet.org/articles/configs/diagnosers.html) |

## Additional ideas from the independent review

A fresh-context Claude Opus 5.5 reviewer at medium effort challenged the burst results using EGM design, codebase, and system-level lenses. The main question was whether four dispatcher batches fill the inbox better because they improve dispatch capacity, whether fuller inbox groups increase database capacity, or whether both effects matter. The current runs support measuring both. They cannot establish the direction of causality. Here are the follow-ups worth carrying into the Linux grid.

| Priority | Hypothesis and experiment | Decision criterion |
| --- | --- | --- |
| 1 | **Find where inbox batching starts to pay.** Sweep offered rate and interval variance with caps 1, 4, and 16 and dispatcher batch counts 1 and 4. Capture queue depth, per-stage completions and in-flight counts, actual inbox group size, pool wait, confirm time, and WAL sync in the same windows. Use these measurements to see whether low dispatch capacity starves the inbox or large groups relieve a database limit. | Advance the smallest group and dispatcher settings that improve goodput and hit the p99 budget. Verify the same result with small producer transactions and with bursts. |
| 2 | **Test mixed-size interference.** Compare an identical 512 B, 4 KiB, and 16 KiB multiset shuffled and in size runs, with a fixed-size arm of the same mean encoded size. Keep entropy, arrival rate, and ordering keys controlled. Track p99 by size, owned bytes in the dispatch and consumer queues, GC pauses and promoted bytes, TOAST placement, and WAL per message. A size-only model fitted on quiet fixed-size runs gives a comparison point for the mixed workload. | Pursue byte budgets, buffers, or codec changes only if the effect remains after controlling for the recorded queue and database costs. |
| 3 | **Price RabbitMQ acknowledgement work.** Compare individual acknowledgements with a dedicated acknowledgement writer. Explore a contiguous committed-delivery frontier for grouped acknowledgement only if settlement leaves visible idle time or prefetch stalls. Measure small messages first and inject a rollback for an earlier delivery within a group. | Require all acknowledged deliveries to have a durable business effect. Stop if settlement time accounts for little of the measured delay. [RabbitMQ acknowledgement semantics](https://www.rabbitmq.com/docs/confirms) |
| 4 | **Remove Kafka's poll-wide wait in an experimental arm.** Compare the poll-wide join with bounded transactions across poll groups and a contiguous offset frontier, then vary the offset commit interval independently. Use this experiment for out-of-order work. Use per-partition serial handling as the ordering control. | Require a repeatable gain over the same offset cadence with the poll-wide wait. Verify replay after a crash and a group rebalance, including a deliberately slow or failed earlier offset. |
| 5 | **Separate database wait classes before tuning.** At eight and thirty-two workers, sample pool waits, PostgreSQL WAL insertion and sync waits, B-tree buffer contention, and CPU. Test time-ordered IDs against a seeded shuffled control. Inspect the retention index's effect using a disposable diagnostic schema, then compare any candidate with cleanup running. If WAL sync limits unbatched inbox work, test a small `commit_delay` locally while holding durability fixed. | Reject index and group-commit tuning if the suspected wait class stays small or the fix shifts delay into producer p99 or retention. [PostgreSQL WAL settings](https://www.postgresql.org/docs/17/runtime-config-wal.html) |
| 6 | **Bench broker persistence under equivalent failure expectations.** Add separate single-node local and replicated arms. For RabbitMQ compare classic and quorum queues. For Kafka compare the same replication and flush policy for both producing clients. For JetStream use a durable pull consumer with explicit acknowledgements after inbox commit, then compare the deployed stream replication and disk sync policy. Restart each broker during a deterministic cohort and reconcile durable effects. | Use steady-state throughput and recovery data together for broker selection. [RabbitMQ quorum queues](https://www.rabbitmq.com/docs/quorum-queues) · [JetStream 2.15 persistence options](https://nats.io/blog/nats-server-2.15-release/) |

For the mixed-size and concurrency tests, gather .NET memory and thread-pool counters first. Follow a reproducible spike with a trace that distinguishes allocation rate, promoted bytes, retained payloads, and GC pause time. Keep process memory and CPU from the broker, PostgreSQL, and load generator with the application trace.

## Independent controls and run record

- **RabbitMQ PerfTest and OpenMessaging Benchmark** provide broker controls for matched payload, rate, topology, confirmation, and backlog cases. Use the resulting headroom to decide whether to inspect the broker or the application. [RabbitMQ PerfTest](https://perftest.rabbitmq.com/) · [OpenMessaging Benchmark](https://openmessaging.cloud/docs/benchmarks/)
- **pgbench with the real inbox transaction** provides a database control for marker claim, business write, and commit under concurrent sessions. Pair it with per-data-source Npgsql pool metrics and PostgreSQL wait and WAL observations. [PostgreSQL pgbench](https://www.postgresql.org/docs/17/pgbench.html) · [Npgsql metrics](https://www.npgsql.org/doc/diagnostics/metrics.html)
- **dotnet-counters and a targeted trace** show whether worker count drives allocation, GC pauses, or thread-pool backlog. Correlate by phase with the application and database observations. [Microsoft .NET diagnostics](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters)

For each pair, record the control and candidate source SHAs, fixture seed, benchmark settings, environment, per-run samples, and the workload's required durability and ordering. The results table should include offered and admitted rates, unique handler entries per second, durable effects per second, commit-to-entry p50 and p99, backlog trend, drain time, retry and duplicate counts, and the stage evidence behind the decision. Record omissions such as a timeout, undersampled tail, or unavailable metric alongside the result.

The first decision-quality run set is complete when the serial baseline is reproducible and the RabbitMQ concurrency and Kafka cadence experiments have both supplied a decision at matched load. Use those decisions to select the database, topology, and recovery experiments for the next run.
