# WSL in-memory end-to-end results, 2026-12-15

All 225 arms executed successfully on `cbd6aef`. The full run completed after earlier memory refusals. **The library default of one dispatcher batch stays; this run does not decide it.** At 6,000 offered events/s in memory, one batch saturated. Two batches passed the latency screen in 5 of 5 runs of the Dispatch phase and 0 of 12 in the later Topology phase; four batches passed 5 of 5 and 11 of 12. Both phases interleaved the settings. The run says nothing about 3,000 events/s on disk, and that target stays open.

## Workload and evidence

| Item | Run conditions |
| --- | --- |
| Source and host | `cbd6aeffc77c81233cfe6ba6083d5cc9ca664a9b`, clean checkout. Release snapshot on .NET 10.0.15, Ubuntu 24.04.5 under WSL 2, Ryzen 9 9900X, 20 logical CPUs and 31.3 GiB visible. |
| Services | PostgreSQL 17.11 and RabbitMQ 4.4 on tmpfs. Kafka 4.4.0 used one KRaft broker, replication factor 1 and ordinary container storage. Kafka did not force a topic flush. |
| Load | 8 KiB JSON. Paced windows were 60 seconds. Dispatch used 1,500 and 6,000 offered events/s. Other RabbitMQ phases used 6,000/s. Kafka used paced 1,500/s and 20,000-event bursts. |
| Health | 225/225 memory checks passed, with 11.13 GiB minimum margin and 0.85 GiB maximum sampled runner working set. The startup CPU pressure check passed at 0.96 after 20 seconds. All arms completed with zero harness disturbance flags. |
| Evidence retained | 3 h 19 min and 30.57 GiB of local artifacts. All raw reports reconciled offered, dropped, admitted, first-handler and business-committed counts. All 225 have PostgreSQL statement sidecars. [Per-arm extract](data/wsl-inmemory-2026-12-15/arms.csv). |

The run used the following command on the tested benchmark commit. That snapshot included the experimental library default of two dispatcher batches. The harness explicitly assigned `ConcurrentBatches` for each arm, so this matrix compared those specified settings. The harness on `main` (#47) retains the library default of one. The original artifacts are under `~/.local/share/OutboxExperiments/wsl-followup-full-20261215T094251Z/` in Ubuntu WSL. The checked-in CSV includes each raw report path relative to that directory, both verdicts and their reasons. Reported latencies are medians of the per-arm p99 values across repetitions unless indicated otherwise.

```bash
pwsh -NoProfile -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 \
  -Phase Preflight,Dispatch,Producer,Topology,Tuning,Kafka \
  -InMemory -InMemoryRate 6000 -RunRoot "$run_root"
```

| Phase | Executed | Handler-entry screen | Business-commit and settlement screen |
| --- | ---: | ---: | ---: |
| Dispatch | 30 | 25/30 | 25/30 |
| Producer | 45 | 25/45 | 22/45 |
| Topology | 24 | 11/24 | 11/24 |
| Tuning | 48 | 38/48 | 38/48 |
| Kafka paced | 12 | 11/12 | 11/12 |
| Kafka burst and traced burst | 66 | — | — |
| **Total** | **225** | **110/159** | **107/159** |

The entry screen requires zero drops, the in-window offer, admission and handler-entry ratios of at least 98%, a backlog slope at most 1% of the offered rate in each half, and p99 at most 100 ms for both commit cohorts. The harness's business-commit and settlement screen applies a separate 100 ms p99 budget from scheduled offer to those boundaries and requires zero drops and at least 98% of in-window producer commits to reach each completion boundary within the window. RabbitMQ settlement marks the acknowledgement submission returning, and Kafka settlement marks the covering offset commit returning. PostgreSQL and RabbitMQ were on volatile storage. See the [harness measurement boundaries](../../benchmarks/Outbox.EndToEnd/README.md#interpret-the-results).

```mermaid
flowchart LR
    O["Scheduled offer"] --> C["Producer commit"]
    C --> P["Dispatch claim and publish"]
    P --> R["Consumer receipt"]
    R --> H["First handler entry"]
    H --> B["Business commit returned"]
    B --> S["Broker settlement returned"]
```

## RabbitMQ dispatch and topology

| Dispatcher batches | 1,500/s entry passes | 1,500/s p99 | 6,000/s entry passes | 6,000/s entries/s | 6,000/s p99 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 | 5/5 | 4.62 ms | 0/5 | 4,960 | 12.90 s |
| 2 | 5/5 | 4.64 ms | 5/5 | 5,998 | 41.73 ms |
| 4 | 5/5 | 4.62 ms | 5/5 | 5,998 | 45.19 ms |

At 1,500/s the earlier 9.7 → 5.7 ms result did not reproduce in this in-memory run. The earlier run used ordinary storage, four producer workers instead of eight, and a different harness snapshot. The difference between sessions leaves the earlier on-disk effect unconfirmed. At 6,000/s the one-batch arm filled batches of 100 and accumulated over 1,000 committed-but-not-entered events/s in the second half of every run. Two and four batches handled the offered rate in Dispatch.

The later Topology phase **repeated the exact two- and four-batch control options**. Both still delivered roughly 5,998 entries/s. The two-batch control missed all three tail budgets later, with second-half p99s of 510, 866 and 752 ms, zero drops and second-half backlog slopes within ±1.2 events/s. Four batches missed once, with a worst-half p99 of 100.24 ms. Both settings were slower than in Dispatch, and elapsed session time may explain part of that shift.

![Worse half-window p99 for each early Dispatch and later Topology control at 6,000 events per second](data/wsl-inmemory-2026-12-15/dispatch-repeat-tails.png)

| Inbox workers / cap | 2 batches passes and p99 | 4 batches passes and p99 |
| --- | ---: | ---: |
| 8 / 4 | 0/3 · 456.1 ms | 2/3 · 53.8 ms |
| 8 / 16 | 0/3 · 374.4 ms | 3/3 · 59.0 ms |
| 16 / 4 | 0/3 · 296.7 ms | 3/3 · 47.9 ms |
| 16 / 16 | 0/3 · 94.0 ms | 3/3 · 49.3 ms |

Across the four inbox settings, two batches passed 0 of 12 runs and four batches 11 of 12. Run order within the phase does not explain this gap: the arms were shuffled within each round and the two settings ran interleaved between 11:11 and 11:39 UTC. The gap did not appear in the earlier Dispatch phase, which was interleaved too and where both settings passed 5 of 5. Why it appears only later is open, and a dependence on the state of the session or host is not ruled out. In every round the lowest two-batch p99 was above the highest four-batch p99: 92.2 against 53.4 ms, 94.0 against 60.5 ms and 456.1 against 90.3 ms. The comparison was chosen after seeing the data. It covers 6,000/s with PostgreSQL and RabbitMQ in memory and says nothing about 3,000/s on disk.

All eight Topology settings delivered 5,997–5,998 entries/s with no drops. With eight workers, cap 16 reduced median WAL syncs/s by about 12% with two batches and 14% with four. Raising worker count to 16 increased WAL syncs/s by 20–31% relative to the matching eight-worker variant. These are useful transaction-shape signals for an on-disk cap comparison. The observations leave the on-disk tail and the best worker count open.

### The tail comes in bursts

The raw reports hold a commit-to-entry p99 for every second of the window. The two-batch Topology runs had a median second of 38–48 ms, and each had at least one burst of consecutive seconds above 100 ms in the second half of the window. These bursts lasted 2 to 10 seconds and peaked at 0.85–1.60 s. The four-batch runs had a median second of 41–48 ms and a slowest second of 62–137 ms. Outside the bursts the two settings were close. A burst that drains before the window ends leaves the backlog slope near zero, so the slope does not show it.

Every Tuning lane ran with four batches. The `ClaimWithSave` and `BatchPublish` lanes, which ran last, show a different pattern. Their seconds above 100 ms all fell in the first 11 seconds of the window, with first-half p99 up to 278 ms, while second-half p99 was 50–53 ms in all 12 runs. No two-batch arm ran after Topology, so the run does not show whether the two-batch bursts would have continued. The cause of either pattern is not known.

### Where the late tail accumulated

For each of nine matched reports, select messages at or above that run's commit-to-entry p99 and measure each message's stage intervals. In the three late two-batch arms, the median per-message share spent from producer commit to the RabbitMQ consumer callback was **99.2%, 99.5% and 99.2%**. The cohort medians for that interval were **503, 860 and 743 ms**. Median decode-to-handler entry stayed within 4.5–5.7 ms. The same-round four-batch reference intervals were 42, 46 and 65 ms. Full claims accounted for 17–19% of rows in the early two-batch control and 28–30% later. The four-batch control stayed near 15%, which makes claim saturation worth investigating alongside publish and delivery. The timestamp is taken at the benchmark's delivery callback, so the interval includes dispatcher work, publish flow, broker queueing, client scheduling and any backpressure from acknowledgement or prefetch credit. [Callback timestamp implementation](../../benchmarks/Outbox.EndToEnd/Program.cs).

Per-run app allocation and CPU were similar in the early and late two-batch controls, about 21 KB and 435–443 µs per admitted message. Total reported managed GC pause time was 507–519 ms early and 523–534 ms late across load and drain. These aggregates leave individual pause overlap unresolved. PostgreSQL recorded no checkpoints, other clients or writes in other databases in those sampled windows. The per-run WAL counters and cumulative statement times also lack event timing. [PostgreSQL 17 monitoring statistics](https://www.postgresql.org/docs/17/monitoring-stats.html).

## Producer admission and end-to-end latency

| Producers × events/transaction | Handler / settlement passes | Entries/s | Commit→entry p99 | Offer→settlement p99 | Median drops |
| --- | ---: | ---: | ---: | ---: | ---: |
| 4 × 1 | 0/5 · 0/5 | 2,520 | 7.4 ms | 124.7 ms | 208,523 |
| 16 × 1 | 0/5 · 0/5 | 5,450 | 57.7 ms | 109.7 ms | 32,537 |
| 4 × 3 | 0/5 · 0/5 | 5,362 | 45.5 ms | 205.8 ms | 37,392 |
| 16 × 3 | 1/5 · 1/5 | 5,998 | 106.0 ms | 115.8 ms | 0 |
| 4 × 5, control | 4/5 · 3/5 | 5,997 | 48.0 ms | 60.5 ms | 0¹ |
| 4 × 5, queue 2,048 | 5/5 · 3/5 | 5,998 | 47.5 ms | 80.8 ms | 0 |
| 8 × 5 | 5/5 · 5/5 | 5,998 | 47.1 ms | 56.3 ms | 0 |
| 8 × 5, `CommitWithInsert` | 5/5 · 5/5 | 5,998 | 53.6 ms | 62.8 ms | 0 |
| 16 × 5 | 5/5 · 5/5 | 5,998 | 53.1 ms | 62.7 ms | 0 |

¹ One four-producer control dropped 235 offers. Commit-to-entry p99 measures admitted events.

**Eight producers at five events per transaction** is the useful reference configuration for this workload. Sixteen produced the same delivered rate and a higher median p99. The larger queue removed the observed admission drops but left the business and settlement pass count at 3/5. Its median offer-to-producer-commit p99 rose from 21.0 to 51.6 ms with mixed paired directions. Increasing queue depth can trade admission for wait time, so judge it using the scheduled-offer boundary.

## RabbitMQ and PostgreSQL tuning

All 48 tuning executions admitted their full cohort and delivered approximately 5,996–5,998 entries/s. Each lane used three matched rounds. Deltas are candidate minus that lane's own control. The typical-second p99 is the median of the per-second p99 over seconds 3–59, taken from the raw reports, so a few slow seconds barely move it. It was chosen after seeing the data. The shared-source controls ranged from about 51 to 262 ms p99 with the same effective knobs. The harness randomized within lane, and lanes ran serially.

| Option | Entry passes, control → candidate | Handler-p99 delta by round (ms) | Typical-second p99 by round, control → candidate (ms) | Decision from this run |
| --- | ---: | ---: | ---: | --- |
| Separate RabbitMQ publisher connection | 2/3 → 3/3 | −86.7, −26.8, −9.9 | 49.3, 49.6, 50.2 → 39.9, 39.6, 39.3 | Lead, needs a rerun. Candidate ran second in all three pairs while the controls improved, so the whole-window deltas are confounded with order. Median app CPU per message was about 6% lower. |
| `ClaimWithSave` | 1/3 → 3/3 | −44.5, −162.3, −8.2 | 51.7, 52.1, 52.4 → 51.4, 50.8, 51.9 | No effect outside the bursts. The deltas come from the first seconds of the window. Candidate ran first twice. The SQL marker matched approximately 6% full batches, with about 2,868 WAL syncs/s on both sides. |
| Dedicated dispatch data source | 2/3 → 3/3 | −26.0, −9.0, −0.5 | 48.4, 49.2, 48.4 → 50.3, 48.5, 47.7 | Test pool isolation under measured contention. Keep the dedicated control for variants that use it. |
| `CommitWithInsert` | 2/3 → 3/3 | −2.4, −3.5, −82.5 | 47.6, 46.9, 51.6 → 45.5, 46.7, 46.6 | Mixed across phases. In Producer it shortened mean transaction time (3.24 → 2.84 ms) while median handler and settlement tails rose. |
| Publish parallelism 16 → 64 | 3/3 → 3/3 | −3.3, −3.6, −1.6 | 49.7, 49.6, 49.8 → 40.6, 40.3, 44.2 | Lead, needs a rerun. Candidate ran first in one pair. Worse-half p99 rose in two of three rounds, in the first half of the window. Keep the existing default: duplicates after a broker stall grow with parallelism. |
| `BatchPublish` | 1/3 → 2/3 | +46.9, −174.8, −200.7 | 52.5, 52.2, 52.0 → 50.7, 50.0, 50.6 | Tail deltas come from the first seconds of the window. ThreadPool completions fell about 14% at the median and median app CPU fell about 1%. Tail direction varied. |
| No Reset On Close | 2/3 → 2/3 | +1.7, −54.8, +13.9 | 47.3, 54.5, 52.9 → 47.9, 54.9, 53.9 | Dedicated-pool `RESET ALL` calls fell about 5.7%. Latency benefit remains unconfirmed. |
| Async dispatch commit | 3/3 → 3/3 | +0.8, +0.9, −0.9 | 48.1, 49.2, 46.8 → 48.2, 47.2, 46.3 | About 4.3% fewer syncs/s, flat p99 and different dispatcher commit guarantees. Keep the current policy. |

With three pairs per lane, no delta in this table is established. The separate publisher connection and publish parallelism 64 lowered the typical-second p99 in all three rounds, by about 10 ms and by 6–9 ms. Both are leads for a rerun, not results.

The producer array insert in one control recorded 72,000 calls over 360,000 rows and 54.4 seconds of cumulative PostgreSQL execution time. The fresh dispatcher read and inbox insert recorded 19.7 and 18.9 seconds. This ranks statements for diagnosis. Concurrent statement totals cannot attribute time on the end-to-end critical path. For a matched rerun, pair statement deltas with wait events and application timings. RabbitMQ's [connection flow-control guidance](https://www.rabbitmq.com/docs/connections#flow-control) gives a reason to compare publisher and consumer traffic on separate long-lived connections.

## Kafka publisher and consumer progress

The 0 ms linger controls both passed every 1,500/s paced entry and settlement screen, at 9.0 ms Confluent and 9.7 ms Dekaf median entry p99. Confluent linger 1 ms also passed 3/3 at 9.3 ms. Dekaf linger 1 ms passed 2/3 and had one run at 4.70 s p99, with zero dropped offers.

During that failed run the consumer received nothing for **4.94 seconds**. Producers continued to commit. Commit-to-receipt p99 was 4,696 ms and receipt-to-handler p99 was 9.2 ms. The same-round control's largest receipt gap was 16.7 ms. A separate traced Dekaf linger 1 ms burst placed its largest tail before the publisher call. Its commit-to-call p99 was 13.13 s, call-to-record-confirm p99 9.02 ms and confirm-to-receipt p99 269 ms, across 500 sampled events. Those stage percentiles are separate distributions. The paced outage and traced burst support instrumenting the same boundaries in a common reproduction. The paced gap split one five-event producer transaction. One message arrived and settled before the gap, and its four siblings arrived when receipts resumed. The failed run also recorded 81 full 100-row dispatch claims, while the other 11 paced runs recorded zero. That histogram puts dispatch backlog on the investigation list, with its timing relative to the receipt gap still open.

![Producer commits and consumer receipts during the Dekaf control and 1 ms linger runs](data/wsl-inmemory-2026-12-15/dekaf-paced-receipt-gap.png)

| Burst variant | Confluent entries/s · p99 | Dekaf entries/s · p99 |
| --- | ---: | ---: |
| Control | 8,085 · 1,255 ms | 7,667 · 1,732 ms |
| Linger 1 ms | 7,955 · 1,569 ms | 3,119 · 5,515 ms |
| Linger 5 ms | 7,346 · 1,692 ms | 8,473 · 1,451 ms |
| Parallelism 1 | 4,759 · 3,168 ms | 3,181 · 5,333 ms |
| Parallelism 4 | 8,122 · 1,591 ms | 5,400 · 2,742 ms |
| Parallelism 64 | 8,132 · 1,262 ms | 8,194 · 1,263 ms |
| Batch publish | 8,114 · 1,267 ms | 8,352 · 1,396 ms |
| Batch publish and parallelism 64 | 8,203 · 1,223 ms | 8,231 · 1,251 ms |
| Four partitions | 7,878 · 1,589 ms | 7,698 · 1,746 ms |
| Eight partitions | 7,519 · 1,744 ms | 7,577 · 1,565 ms |

Each burst row has three repeats per client. The six additional traced burst arms are in the [per-arm extract](data/wsl-inmemory-2026-12-15/arms.csv). The burst used 100 events per transaction and per-message producer business writes. The paced workload used five events per transaction and per-operation writes. They also share a Confluent benchmark receiver, so this is a publisher comparison. Linger 5 ms and batch publish for Dekaf are burst leads for a matched paced rerun. These paced results favor the measured 0 ms control over the measured 1 ms Dekaf setting. Kafka Streams, Schema Registry, replication/failover and multi-broker scaling remain outside these measurements. [Apache Kafka producer configuration](https://kafka.apache.org/41/configuration/producer-configs/#producerconfigs_linger.ms).

## Decisions and next experiments

1. **Harness and reporting.** The benchmark-only changes are on `main` (#47). Export both screen verdicts, reasons, admit/drop and offer-to-settlement latency in the matrix and session summaries. The current producer stall flag checks scheduled-to-producer-commit p99 and stayed false during the Dekaf receipt gap. Add receiver, first-handler and settlement gap metrics with backlog recovery. Formalize early, middle and late identical controls and counterbalance A/B order within blocks, including Kafka control versus linger. Keep the recorded arm order and startup pressure. Add interval host pressure, effective service and client settings, and result-write volume and timing. A diagnostic A/A with identical options and alternate report sinks can test whether accumulating artifact I/O explains later tails. Use the same binary and preserve report accounting.
2. **Dispatcher default and durable target.** First reproduce the late tail with the exact eight-worker, cap-four configuration, interleave two and four batches in balanced AB/BA blocks early and late, and repeat identical controls to measure drift. Take clean timings and collect diagnostics in separate runs. On real disk compare one and two batches near the single-batch capacity boundary, with 1,500/s as a low-load regression check and caps 1 and 4 represented. Agree the gate before measuring. At 3,000/s compare cap 4 versus 16 at fixed worker and dispatcher counts, keep ordinary fsync and broker settlement guarantees, and require zero drops, stable backlog, business and settlement goodput and the agreed p99 budget in repeated windows. For the pending default decision, follow the registered on-disk Readiness, pilot and DispatchCheck procedure, including the original pairing, exclusion and retry rules at both caps. Agree any replacement criterion before seeing the new runs. [Historical acceptance rule](quiet-session-wsl-2026-12-07.md#12-next-measurements). The [harness guide](../../benchmarks/Outbox.EndToEnd/README.md#the-memoryladder-and-dispatchcheck-phases) specifies the pilot, WAL-sync pairing, retry seeds and same-boot and mount checks. The only completed Readiness run, on 2026-12-09, ended NO-GO, so the counted gate has not run and the default stays at 1.
3. **Attribute the tail before changing library code.** In separate diagnostic runs, join timestamps for producer commit, dispatcher wake/claim, batch admission, publish call and confirm, receipt, handler and settlement. Sample throughout both halves because the current RabbitMQ dispatch trace can fill its first-eligible sample cap early. Correlate ready/unacked queues, publisher flow/blocked events, prefetch and ack rate, PostgreSQL waits and WAL activity, host pressure, .NET ThreadPool queue and GC pause events. Earlier commit-to-claim delay points to dispatcher availability or wake handling. Slower confirmations before the pause point to publisher or broker flow. Regular confirmations during a receipt freeze shift the investigation toward consumer credit, scheduling or polling. Compare trace-on/off controls to bound overhead. Use counters first and collect a bounded EventPipe trace around a reproduced tail. Promote a runtime or allocation change only after a timestamped cost and an equivalent before/after result. [Microsoft .NET diagnostics](https://learn.microsoft.com/dotnet/core/diagnostics/).
4. **Rerun the two configuration leads.** Compare the separate publisher connection and publish parallelism 64, each against its control, at fixed load and in balanced AB/BA order. Fix the metric before the run, and require improvement across both orders with unchanged admission and screen criteria. `ClaimWithSave` is not a lead from this run; its on-disk comparison stays as planned in the [2026-12-07 analysis](quiet-session-wsl-2026-12-07.md#12-next-measurements). Confirm any candidate on disk and verify partial failure, cancellation and duplicate exposure before broader adoption. For Dekaf, compare linger 0/1/5 around the paced failure, with the same producer business-write shape. Capture dispatch wait, sampled publisher calls and confirmations, producer queue/request timing, broker log end offsets, consumer poll and offset commits on the same timeline as receipt gaps. Keep parallelism, batching, GC and storage defaults subject to these targeted checks.
