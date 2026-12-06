# 8 KiB end-to-end results and local validation decisions

December 4, 2026. **RabbitMQ AMQP 1.0 reached 7,738 first handler entries/s in the Full burst matrix, followed by AMQP 0.9.1 at 7,554/s and Kafka with Confluent at 6,821/s.** The top two throughput ranges overlap. In the first local 1/3/5/10 screen, five and ten events per transaction sustained 3,000 offered events/s within the exploratory p99 budget. Each cell has one 20-second round. [Overnight handoff](e2e-matrix-results-2026-12-04.md) · [Local validation plan](e2e-local-validation-2026-12-04.md)

**E2E entry p99** starts when the producer observes PostgreSQL commit success and stops at first entry into inbox business code after deduplication. Producer transaction time, durable inbox completion, and broker settlement have their own clocks. Burst entries/s measures drain as a submitted cohort moves through the pipeline. Paced entries/s counts entries in the fixed offer window.

![Two panels comparing 8 KiB end-to-end entry throughput and p99. Five burst routes are plotted on the left. At 3,000 offered events per second in the right panel, one and four RabbitMQ dispatcher batches have about the same median entry rate, with 27.8 and 44.1 ms median p99 and overlapping run ranges.](data/e2e-follow-up-2026-12-04/8kib-throughput-vs-p99.svg)

## Top ten 8 KiB burst configurations

Five 8,000-event Full rounds per row. Direct Npgsql, 8 KiB generated JSON, synchronous PostgreSQL, in-process wakeup, MarkProcessed, four producers, 100 events per producer transaction, claim cap 100, four dispatcher batches, and 16 concurrent publishes per batch. Nine rows use SingleTable and Array. Equivalent controls repeated across lanes use their primary broker-screen results. [Full aggregates](data/e2e-matrix-2026-12-04/full-aggregate.csv) · [Ranking and batch diagrams](e2e-batching-diagrams-2026-12-04.md)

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

At cap 16 in the separate 60,000-event RabbitMQ series, one versus four dispatcher batches produced **4,023 vs 6,459 entries/s at burst**. Median actual group size rose from 4.1 to 14.1. With the same controls paced at 3,000/s, median actual groups were 4.0 and 4.2 and entry rates were 2,996 and 2,995/s. Median entry p99 was 28 and 44 ms, with worst runs of 544 and 380 ms. The partial ten-second rerun showed 2,990/s at 29 ms p99 for two dispatcher batches and cap 4, while one dispatcher batch and cap 4 gave 2,975/s at 1,256 ms. Each short arm ran once. Both RabbitMQ series used the historical 100-event producer transaction. [RabbitMQ aggregates](data/e2e-matrix-2026-12-04/rabbit-aggregate.csv) · [Short paced rerun](e2e-paced-batching-follow-up-2026-12-04.md#rabbitmq-comparison)

## First local screen with 1, 3, 5, and 10 events per transaction

Windows with Docker Desktop, AMQP 0.9.1 classic, eight inbox workers, cap four, one dispatcher batch, four producer workers, 8 KiB generated JSON, and synchronous PostgreSQL. Each transaction wrote one business row and 1, 3, 5, or 10 events. Every cell ran once for 20 seconds. All admitted events reconciled durably in all eight arms, with zero observed duplicates. Four arms met the pace and 100 ms entry-p99 criteria. [Screen CSV](data/e2e-follow-up-2026-12-04/rabbit-operation-shapes-windows.csv)

| Offered events/s | Events/transaction | Entries/s | Entry p99, first / second half | Dropped offers | Screen |
| ---: | ---: | ---: | ---: | ---: | --- |
| 1,500 | 1 | 1,344 | 8.8 / 8.4 ms | 2,853 | Missed, offers dropped |
| 1,500 | 3 | 1,499 | 273.0 / 11.7 ms | 0 | Missed, first-half p99 |
| 1,500 | 5 | 1,499 | 12.3 / 12.2 ms | 0 | Meets screen |
| 1,500 | 10 | 1,499 | 13.4 / 12.9 ms | 0 | Meets screen |
| 3,000 | 1 | 1,339 | 9.0 / 8.5 ms | 32,937 | Missed, offers dropped |
| 3,000 | 3 | 2,116 | 42.3 / 53.7 ms | 16,869 | Missed, offers dropped |
| 3,000 | 5 | 2,997 | 28.3 / 19.7 ms | 0 | Meets screen |
| 3,000 | 10 | 2,997 | 20.6 / 18.6 ms | 0 | Meets screen |

At 3,000 offered events/s, scheduled offer to producer commit p99 was 227.4 ms for one event and 749.8 ms for three, compared with 20.9 ms for five and 22.3 ms for ten. The low commit-to-entry p99 for one event covers admitted events. The producer queue dropped over half the offers at 3,000/s. In the zero-drop three-event arm at 1,500/s, all 450 messages over 100 ms committed in the first two seconds. The longest sample spent about 1,014 ms before broker receipt and 4.7 ms between receipt and entry. A traced repeat is needed to localize that pre-receipt delay. Offer schedule-lag p99 stayed between 15.3 and 15.5 ms across the eight arms.

Keep five events per operation for the prepared inbox topology screen. Repeat the three-event arm at 1,500/s, and isolate producer transaction capacity at one and three events using the same inbox topology. Compare the producer-side `CommitWithInsert` option at fixed event rate with the matching Array or Batch control. Keep the 100 ms p99 screening threshold and report drops, producer timing, and entry latency together.

Run ID `20261204T210325Z-rabbitbatching-1f4846f6997847c3899a1643401efa91`. Checkout `cc4c65c` plus the recorded working tree. Private executable SHA-256 `EB3A932903E7145D8C448CB881742A7AD26BBAF6334562E0EBDE3764A490908A`. The raw JSON, logs, and provenance manifest remain in the local run directory under `%LOCALAPPDATA%/OutboxExperiments/execution-20261204T210205Z-8b19d5f6/01-operation-shape/`.

## RabbitMQ topology screen at 3,000 offered events/s

One 20-second round per cell. All 27 arms durably reconciled, with zero observed duplicates. Across all arms, 1,586,780 of 1,620,000 offered events were admitted and entered the handler. Sixteen arms met the pace screen. Passing arms delivered 2,995.50–2,997.25 entries/s at the shared rate. [Topology CSV](data/e2e-follow-up-2026-12-04/rabbit-topology-windows.csv)

| Screen finalist | Workers | Inbox cap | Dispatcher batches | Entries/s | First / second half p99 | Mean group |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Lowest worst-half p99 | 4 | 4 | 2 | 2,996.45 | 23.89 / 22.69 ms | 3.28 |
| Highest in-window entry rate | 8 | 4 | 4 | 2,997.25 | 25.69 / 20.81 ms | 2.10 |

The finalists differed by 16 handler entries over 20 seconds. At inbox caps 1, 4 and 16, respectively, 2/9, 8/9 and 6/9 arms passed. With four workers, the three cap-one cells admitted all 60,000 events but entered just 1,350–1,402/s while backlog grew. The three cap-four cells with the same worker count passed at about 2,996/s. The median actual group at cap 16 was 2.57. This screen measures actual group fill at the offered rate and selects candidates for further timing.

## RabbitMQ finalist rate sweep

Each finalist ran once at each offered rate, with alternating order and the same five-event business transaction and inbox cap of four. All eight arms reconciled. The table shows first entries per second, the worse half-window p99, and dropped offers. At 4,500 and 6,000/s, the eight-worker arm kept latency below 100 ms for admitted work while dropping offers. Both rates failed the full screen. [Cross-rate CSV](data/e2e-follow-up-2026-12-04/rabbit-finalist-rate-screen-windows.csv)

| Offered events/s | 4 workers, 2 dispatcher batches | 8 workers, 4 dispatcher batches |
| ---: | --- | --- |
| 1,500 | 1,499/s, 21.5 ms, zero dropped, pass | 1,499/s, 12.9 ms, zero dropped, pass |
| 3,000 | 1,848/s, 10.27 s, 7,320 dropped | 2,958/s, 45.3 ms, zero dropped, pass |
| 4,500 | 3,031/s, 5.43 s, 4,845 dropped | 4,161/s, 54.5 ms, 5,395 dropped |
| 6,000 | 3,206/s, 5.85 s, 29,530 dropped | 4,142/s, 56.2 ms, 35,765 dropped |

The four-worker configuration passed its initial 3,000/s topology cell and missed the repeat in this rate sweep. Repetition and longer windows determine the supported rate. This sweep gives 1,500/s as the shared low-rate comparison and advances the eight-worker configuration to 3,000/s confirmation.

## RabbitMQ finalist confirmation on Windows

Each group ran five 60-second windows. The two 1,500/s configurations alternated order each round. The inbox cap and producer transaction remained at four and five events, respectively. All 15 arms reconciled. The eight-worker configuration is the only one that met the screen in all five rounds at an offered rate tested for confirmation. [Confirmation CSV](data/e2e-follow-up-2026-12-04/rabbit-finalist-confirmation-windows.csv)

| Offered events/s | Workers | Dispatcher batches | Screen passes | Median entries/s [range] | Median entry p99 | Worst half-window p99 | Total drops |
| ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: |
| 1,500 | 4 | 2 | 4/5 | 1,499.67 [1,499.55–1,499.68] | 16.84 ms | 125.20 ms | 0 |
| 1,500 | 8 | 4 | 5/5 | 1,499.50 [1,498.10–1,499.67] | 38.23 ms | 78.36 ms | 0 |
| 3,000 | 8 | 4 | 1/5 | 2,975.92 [2,954.63–2,998.60] | 46.53 ms | 53.08 ms | 6,475 |

Use the eight-worker configuration as the **1,500/s Windows baseline** when the exploratory 100 ms p99 matters. Four workers gave lower median p99, and its worst half missed the budget. At 3,000/s, the eight-worker run group lost about 0.72% of offers across the five rounds. The p99 there measures admitted events. These are confirmation points for this workstation, topology and five-event fixture. The raw attempts are under `06-confirm-3000-w8-cap4-cb4` and `07-confirm-1500` in the same execution directory.

## Producer `CommitWithInsert` pairs

Three matched 20-second pairs per workload. Keep direct Npgsql, SingleTable, Array, four producers, eight workers, cap four, and one dispatcher batch constant. Twelve of twelve arms reconciled, with zero duplicates. Offers were over 99.9% in-window in these paired arms. All half-window entry p99 values were below 100 ms and backlog growth did not exceed 4.6 events/s. Drop counts determined misses. [One-event CSV](data/e2e-follow-up-2026-12-04/commit-with-insert-one-event-windows.csv) · [Three-event CSV](data/e2e-follow-up-2026-12-04/commit-with-insert-three-events-windows.csv)

| Workload | Screen pass, control → candidate | Handler entries/s difference, median [range] | Dropped offers, control → candidate by round |
| --- | --- | --- | --- |
| One event at 1,500/s | 0/3 → 2/3 | +150.9 [−348.1, +507.5] | 2,846 → 0 · 9,992 → 0 · 2,840 → 9,807 |
| Three events at 3,000/s | 2/3 → 2/3 | +0.6 [−723.6, +596.1] | 0 → 0 · 11,190 → 0 · 0 → 15,099 |

The paired effect reversed between rounds two and three for both workloads even though the candidate ran first in both rounds. Median insert-to-entry p99 change was −0.02 ms for one event and +2.36 ms for three. One-event transactions remain a candidate for more measurement. The three-event screen does not establish a benefit or a default change. The raw artifacts and `tuning-pairs.csv` remain under `03-producer-1-at-1500` and `04-producer-3-at-3000` in the same execution directory.

## Pause replay and partition readiness

The three-event RabbitMQ arm at 1,500/s passed both the uninstrumented repeat and the separate traced repeat with zero drops. Worst half-window p99 was 12.11 ms without instrumentation and 12.47 ms with instrumentation. The traced run's longest interval between handler entries was 13.65 ms. It saved the GC EventPipe trace, 100 PostgreSQL samples, UTC bounds, and 512 sampled dispatcher batches. The earlier roughly one-second pre-receipt outlier did not recur, so its cause remains open. See `08-pause-recheck-86de6ffd` under the same local execution directory.

E12 passed a 12-second readiness smoke for both partitioned SingleTable (`L1-U-P`) and partitioned Split (`S-U-P`) on an isolated PostgreSQL 17.11 container. Both arms ran one observed purge and had no lost, pending, foreign, or unexplained duplicate IDs. E12 now shares the same cleanup interval between its manual purge timer and options validation. Its expired-partition metric also materializes the attached bounds before filtering, which fixed the first SingleTable smoke's `P0001` failure. The smoke confirms runnable arms. It gives no timed verdict on partitioning versus plain tables. The provider's general filtered-bound helper hardening remains a separate issue. The successful raw artifacts are under `08-e12-partition-smoke-ab0b63d9`. [E12 smoke CSV](data/e2e-follow-up-2026-12-04/e12-partition-smoke-windows.csv) · [Benchmark-only fix](../../benchmarks/Experiments/e12-split-layout/Program.cs)

## Mean time per event

Matched 8 KiB Full bursts with eight workers and cap 16. The values pool the five 8,000-event runs. Inbox time includes handler work, remaining work in the group, and the durable commit. RabbitMQ records acknowledgement submission. Kafka records the offset commit reply, and JetStream records the acknowledgement reply. [Source and boundaries](SESSION-SUMMARY-2026-12-04.md#mean-per-message-times-in-the-matched-8-kib-bursts)

| Route | Producer commit → broker receive | Producer commit → handler entry | Handler entry → durable commit | Durable commit → settlement |
| --- | ---: | ---: | ---: | ---: |
| RabbitMQ AMQP 1.0 | 144.38 ms | 164.81 ms | 8.66 ms | 0.04 ms |
| RabbitMQ AMQP 0.9.1 | 194.16 ms | 207.32 ms | 8.13 ms | 0.07 ms |
| Kafka Confluent | 301.51 ms | 309.49 ms | 7.49 ms | 2.03 ms |
| Kafka Dekaf | 1,981.81 ms | 1,985.77 ms | 4.63 ms | 1.06 ms |
| NATS JetStream | 647.50 ms | 685.60 ms | 6.08 ms | 8.43 ms |

Confluent and Dekaf fed the same Confluent consumer on one assigned partition and one replica, with zero linger and publisher batch mode disabled. The largest observed Dekaf delay was before receive. The next comparison needs to separate producer publish time from dispatch and broker queueing. Kafka’s 4 KiB paced test improved entry p99 at 500/s from 271 ms with one directly assigned partition to 122 ms with eight, with all partition counts near the same offered rate. At 250/s, batching Kafka offset commits brought entry p99 from 240 to 189 ms and increased durable-commit-to-settlement p99 from 0.7 to 109 ms. Those experiments cover a database-backed pipeline and a fixed consumer assignment. [Kafka results and limitations](e2e-matrix-results-2026-12-04.md#result-7-kafka-offset-commits-and-partitions)

## What each setting has shown

| Setting | Evidence and scope |
| --- | --- |
| Inbox cap and workers | Cap 1 → 16 at eight workers and four dispatcher batches raised AMQP 0.9.1 Full burst throughput from 2,671 to 7,554/s. Actual group fill explains why the gain can shrink under pacing. Worker count and inbox cap will vary independently in the local plan. [Batch charts](e2e-batching-diagrams-2026-12-04.md) |
| Publisher connection | Dedicated vs shared gave 7,757 vs 6,458/s in the separate 60,000-event burst. Ranges overlapped and both gave about 2,995/s at 3,000 offered/s. [Publisher lane](e2e-matrix-results-2026-12-04.md#result-3-the-publishers-connection-and-the-queue-type) |
| Storage and writer | At cap 1, SingleTable producer rates for Array / Batch / COPY were 11,142 / 12,106 / 10,878/s. Split yielded 10,445 / 11,643 / 11,059/s. Handler rates across the grid stayed around 2,664–2,690/s. The writer order still needs a matched 1/3/5/10 event producer comparison. [Writer grid](e2e-matrix-results-2026-12-04.md#result-6-outbox-layout-and-writer) |
| MarkProcessed, DeleteMessage, DeleteInline | In the separate quiet Linux completion test at 8 KiB, SingleTable MarkProcessed, Split MarkProcessed, and DeleteMessage took 1.765, 1.517, and 2.635 ms per 100 rows, respectively. At 512 B, deletion was 1.067 ms vs 1.823 ms for marking. `DeleteInline` uses a 2,000-byte stored-size cutoff. [Completion tests](experiments-2026-11-12-pr10.md#a1-princz-delete-and-princz-split-rows) |
| LISTEN/NOTIFY, WAL, poll | Smaller-message tests observed about 0.7 ms LISTEN wake and 7.1 ms E2E p99, 0.1 ms WAL wake, and 4,939 ms poll-only E2E p99 with a 5 s poll. The figures mix wake-only and E2E endpoints. WAL uses logical replication, a temporary slot, and a sender per watcher. [Wakeup evidence](../../README.md#waking-the-dispatcher) |
| EF inbox | At cap 1, a new EF context per scope with tracked writes showed 23–28% lower throughput than direct Npgsql across the four reported scenarios. An EF session running raw business SQL was 3–12% lower. The isolated terminal-savepoint A/B and tracked EF at cap 16 still await measurement. [EF comparison](e2e-matrix-results-2026-12-04.md#result-5-ef-core-inbox-against-direct-npgsql) |
| Serialization and compression | The Full run used generated JSON, with 4–14 μs average consumer decode in the cap-16 rows. A separate 4 KiB Kafka publisher/decode test gave 11,740/s for JSON vs 10,154/s for MessagePack. Compressible 8 KiB JSON stored about 2,854 B with PGLZ vs 3,038 B with LZ4 in a separate test, and claim-to-arrival ranges overlapped. Compare identical logical events and report encoded and stored bytes before choosing a codec. [Codec and storage evidence](SESSION-SUMMARY-2026-12-04.md#storage-codecs-and-tuning-evidence) |
| Async dispatcher outcome commit | A separate Windows dispatch-only workload at 8 KiB and parallelism 64 improved from 4,511 to 6,285/s. Recent dispatcher outcomes can be lost on crash and deliveries can repeat. Producer and inbox commits remain synchronous in the planned comparison. [Tuning evidence](../../README.md#performance-tuning) |
| Dedicated pool and No Reset On Close | A quiet Linux store operation improved from 0.181 to 0.084 ms under a dedicated-pool bundle. The reset setting’s isolated effect remains open. [Tuning evidence](../../README.md#performance-tuning) |
| CommitWithInsert and ClaimWithSave | One-event 8 KiB producer save reached 758 vs 607/s with CommitWithInsert using Array. COPY cannot use it. ClaimWithSave was near flat in a 512 B localhost component test. [Tuning evidence](../../README.md#performance-tuning) |
| BatchPublish and publish parallelism | BatchPublish was about flat at parallelism 16 and roughly 1.1× at 64 in its earlier lane. Separately, parallelism 16 → 64 gave 6,080 → 7,501/s at 8 KiB with overlapping ranges and additional in-flight work. Pair each switch before trying combined settings. [Tuning evidence](../../README.md#performance-tuning) |
| PostgreSQL partitions | The published 8 KiB results cover unpartitioned tables. A completed paired plain/partitioned timing result has not been recovered. Inbox partitioning needs a deduplication-safe key and retention query. [Partition history](SESSION-SUMMARY-2026-12-04.md#postgresql-partitioning-follow-up) |

## Two starting configurations

Use the same direct Npgsql, 8 KiB generated JSON, SingleTable, Array, MarkProcessed, synchronous commits, RabbitMQ AMQP 0.9.1 classic queue, and 16 concurrent publishes per dispatcher batch for both starts. Keep five events per operation for the confirmed baseline. Hold each producer shape fixed when comparing alternatives. Use in-process wakeup in the initial comparison and test LISTEN/NOTIFY and WAL separately for cross-process deployments.

| Goal | Start with | What earns the choice |
| --- | --- | --- |
| Confirmed Windows baseline | Eight workers × cap 4, four dispatcher batches, at 1,500/s | Passed all five 60-second windows. Use this topology as a control for storage, wakeup, producer and dispatcher tuning. At 3,000/s it passed one of five, so capacity at that higher rate remains open. |
| Lower-median latency candidate | Four workers × cap 4, two dispatcher batches, at 1,500/s | Median entry p99 was 16.84 ms versus 38.23 ms for the baseline, and one half-window reached 125.20 ms. Confirm the worst round under repeated load before selecting it for a p99 budget. |

The 100 ms entry p99 is an exploratory screen. Report the highest passing rate and the low-latency result separately. Use the same quiet Windows or WSL environment for both sides of each pair. The earlier overlap-contaminated timing screen is excluded. [Local validation plan](e2e-local-validation-2026-12-04.md) · [Artifact and collision history](SESSION-SUMMARY-2026-12-04.md#historical-artifact-provenance)
