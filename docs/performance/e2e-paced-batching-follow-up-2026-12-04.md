# Fixed-rate inbox batching follow-up

December 4, 2026. `core-review-fixes` at `c1ce58e` with local benchmark changes. The [research brief](2026-12-04-inbox-outbox-research.md) records the current inbox, dispatch, and wakeup features. The [overnight matrix](e2e-matrix-results-2026-12-04.md) supplies the historical burst and paced controls.

## RabbitMQ comparison

`RabbitBatching` varies the maximum inbox transaction size and dispatcher concurrency while keeping the message rate and workload fixed within each block. This comparison uses RabbitMQ AMQP 0.9.1 with a classic queue, direct Npgsql, eight inbox workers, 8 KiB JSON, four producer workers, producer transactions of 100 messages, prefetch 256, and 16 concurrent publishes per dispatcher batch. The benchmark uses synchronous PostgreSQL commits and reconciles every admitted message through inbox business commit and RabbitMQ acknowledgement submission.

The first Windows screen completed all 24 arms while another session built and ran comparisons on the same host. The benchmark Release output also changed partway through. Exclude that run from timing comparisons. The rerun used a separate copy of the original Release output. All 121 files matched the initial manifest before the copy. Four arms at 3,000 offered messages/s completed before the rerun was stopped. No new EF timing comparison ran.

The report uses a 100 ms exploratory p99 budget on each half's producer-commit cohort. The runner also checks that no work drops, actual offers and producer commits keep up with the schedule, first entries keep up with commits, and backlog grows by at most 1% of the offered rate in each half. [Harness and screen criteria](../../benchmarks/Outbox.EndToEnd/README.md#interpret-the-results)

| Dispatcher batches × inbox cap | In-window first entries/s | Cohort p99 | Mean group size | Screen |
| --- | ---: | ---: | ---: | --- |
| 2 × 1 | 2,617 | 1,781 ms | 1.00 | Outside |
| 2 × 4 | 2,990 | 29 ms | 3.14 | Meets |
| 1 × 4 | 2,975 | 1,256 ms | 3.48 | Outside |
| 4 × 8 | 2,856 | 201 ms | 5.21 | Outside |

Each row covers a single ten-second offer window. All four had zero drops and durable reconciliation. The `2 × 4` arm is a candidate for this load. The `1 × 4` arm illustrates that a near-target entry rate can coexist with a long tail. The raw files are under `benchmarks/Outbox.EndToEnd/bin/matrix/20261204T165904Z-rabbitbatching-45d957f40c554a7399bb52f9480285df` in the source checkout.

The five-round overnight comparison gives the stronger basis for prioritization. At 3,000 offered/s, cap 16 reached roughly 2,995–2,996 first entries/s with either one or four dispatcher batches. Median p99 was 28 ms and 44 ms, respectively. Worst p99 reached 544 ms and 380 ms. At burst, the same dispatch change raised cap-16 throughput from 4,023 to 6,459 entries/s. Median actual group size rose from 4.1 to 14.1 at burst and from 4.0 to 4.2 at 3,000/s.

## Kafka completion audit

Reconciled the initial and resumed plans by case ID on the same benchmark application hash. Full completed 405/405, RabbitMQ 120/120, Smoke 6/6, and Kafka 75/75. Kafka recorded 56 initial passes, seven initial drain timeouts, and 12 pending arms. The 19 retries passed. The seven incomplete burst attempts and their original 60 s drain deadlines remain alongside the successful retries with 300 s drain deadlines. [Attempt ledger](data/e2e-follow-up-2026-12-04/kafka-attempts.csv)

At 500 offered/s all partition counts have five complete runs. One, four, and eight directly assigned partitions had median first-entry p99 of 271, 133, and 122 ms. Their worst runs reached 13.43 s, 1.24 s, and 139 ms, respectively. All three medians were within one entry/s of the offered rate. These comparisons cover the harness consumer with fixed assignment. Real subscribed consumer groups and rebalance recovery are separate measurements.
