# Outbox end-to-end benchmark drift report

Historical audit of the earlier evidence. The [compaction summary](SESSION-SUMMARY-2026-12-04-local-validation.md) records the later runtime validation.

December 4, 2026. Scope covers the benchmark, performance notes, diagrams, and samples discussed in the benchmark review. Reviewed against the `core-review-fixes` working checkout at `c1ce58e` and the recorded run outputs. Findings concern what the existing data can support and where benchmark descriptions can be confused with production behavior.

## e2e-batching-diagrams-2026-12-04.md

- The Full matrix ranking used 100 outbox events and 100 modeled producer business rows per PostgreSQL transaction. That fixture differs from the intended workload of one operation emitting 1, 3, 5, or 10 events, so the ranking does not establish a winner for the intended workload. The new paced profile changes both the count and the business-write shape. [Historical ranking and controls](e2e-batching-diagrams-2026-12-04.md)
- The top-ten ranking and the 7,757/s dedicated RabbitMQ publisher result use different cohorts: 8,000 and 60,000 events. The larger value cannot replace the top Full-matrix row in a matched ranking. AMQP 1.0 and AMQP 0.9.1 also had overlapping run ranges in the Full matrix. [Dedicated publisher comparison](e2e-batching-diagrams-2026-12-04.md#rabbitmq-publisher-variants-in-the-longer-burst)

## e2e-matrix-results-2026-12-04.md

- The cause of the Dekaf gap is still open. The matched routes used the same consumer, and the gap appears before broker receipt. The original matrix used single-message publishing at zero linger, while the implementation's accumulator comment describes the partial-batch issue in its callback-and-flush path. The historical matrix cannot establish that specific accumulator behavior as the cause. [Publisher implementation](../../Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs#L36) · [Unfinished lever comparison](e2e-matrix-results-2026-12-04.md#result-8-lever-runs)
- The Kafka partition and offset measurements come from manual assignment in the harness. They leave production consumer-group rebalance, multi-broker placement, and replication costs open. The configured offset age controls commit initiation for the eligible durable frontier. Settlement can take longer. [Kafka harness](../../benchmarks/Outbox.EndToEnd/Broker.Kafka.cs)
- The recorded EF savepoint test verified the terminal savepoint count. The new failure-during-save and redelivery case was compiled, and its behavior has yet to be verified by running it. The standalone EF savepoint performance comparison has no valid result from the interrupted run. [EF rollback case](../../Princz.Outbox.Test/TestCases/InboxProcessingTests.cs)

## e2e-paced-batching-follow-up-2026-12-04.md

- The first follow-up screen overlapped another benchmark and a rebuild. The isolated rerun completed only four 10-second arms at 3,000 offered events/s. Those arms still used the historical 100-event producer fixture. Their results cannot set a p99 winner or a sustainable-rate limit for the new producer profile. [Screen and rerun scope](e2e-paced-batching-follow-up-2026-12-04.md)

## e2e-performance-research-2026-12-04.md

- The planned one-business-operation workload, writer crossover, codec crossover, and layout/completion comparisons have no matched end-to-end results yet. The earlier Array/Batch/COPY rows isolate producer rate with cap-1 inbox processing. Codec microbenchmarks isolate encode/decode and output size. The completed 8 KiB Full matrix held codec and completion policy fixed. [Research plan](e2e-performance-research-2026-12-04.md) · [Storage rows](e2e-matrix-results-2026-12-04.md#result-6-outbox-layout-and-writer)

## README.md

- Component results for async dispatcher commits, the dedicated-pool settings bundle, and CommitWithInsert do not determine their end-to-end effect under 1/3/5/10 events per operation. The pool result also does not isolate No Reset On Close. Async dispatch commits have a different recovery boundary because a crash may forget a recent outcome and cause a republish. [Dispatcher pool and async commits](../../README.md#dispatch-data-source-no-reset-on-close) · [CommitWithInsert](../../README.md#commitwithinsert)
- The LISTEN/NOTIFY and WAL watcher results used small messages. The 8 KiB matrix used the in-process signal, leaving the relative 8 KiB end-to-end benefit and WAL decoding cost unresolved. [Wakeup evidence](../../README.md#waking-the-dispatcher)

## benchmarks/Outbox.EndToEnd/README.md

- The test pause leaves the new operation-shaped workload, completion variants, and tuning comparisons without runtime results. The historical observations remain the evidence for the existing charts. The new settings specify the controlled experiment and its reporting boundaries. [Benchmark guide](../../benchmarks/Outbox.EndToEnd/README.md)
