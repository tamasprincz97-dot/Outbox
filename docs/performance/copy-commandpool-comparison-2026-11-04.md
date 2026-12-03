# COPY, one-trip insertion and CommandPool — 2026-11-04

Status (2026-12-02): a dated record; the measurements below are unchanged. The CommandPool adapter, its pins and
the dispatch comparison harness were deleted in `03021df`, so "keep CommandPool opt-in" no longer applies. The one-trip
producer commit shipped opt-in as `OutboxOptions.CommitWithInsert` ([options.md](options.md#committing-in-the-inserts-round-trip)).
The `SharedArrayPool` retention finding came from the lease-era store; whether it is closed is owner decision O11 of
[results-review-2026-12-02.md](results-review-2026-12-02.md).

Follow-up on PR #4 after JSON writer reuse. This comparison separates producer database writes from dispatch storage, then checks dispatch choices through persistent, mandatory, confirmed RabbitMQ publication. Production code and defaults are unchanged in this round. The existing COPY writer and optional CommandPool integration remain selectable.

**Result:** COPY is a workload-dependent bulk-write candidate; CommandPool lowers some isolated allocation but has no consistent confirmed-delivery throughput win here. The strongest allocation result came from runtime pool retention: about 98.4% lower allocation in the overlapping store workload and 38.7% lower allocation through the real publisher, with more retained memory and inconclusive latency results.

## What is compared

Producer cells execute one real business UPDATE and the outbox save in the same transaction. Actual Array and binary COPY writers are compared alongside paired benchmark-only array adapters. The paired adapters share the actual core metadata pool, lifetime guard and serialization path; their difference is separate insertion/commit versus INSERT+COMMIT in one NpgsqlBatch. Compare that pair to isolate the commit change. A single insert/commit batch does not make the entire business transaction one round trip.

Dispatch cells compare the actual production store, a paired explicit-preparation control, its native auto-preparation variant, and the actual source-pinned CommandPool adapter. The production store already calls PrepareAsync. Enabling MaxAutoPrepare on that unchanged store would not isolate native auto-preparation, so the paired variant omits explicit preparation while using MaxAutoPrepare=16 and AutoPrepareMinUsages=1. Both controls use actual core SQL, command caching, payload reading and owned batches. Other operations delegate to the regular store.

CommandPool additionally retains open logical connections with prepared slots. It is not merely a pool of command objects; core already pools typed command state and retains physical Npgsql connections. Equal maximum budgets do not imply equal actual session use.

## Correctness and environment

The pinned CommandPool package is 0.1.0-outbox.56d4cfd from source `56d4cfdbc9554ef19c27e9a13d076186c349fd16`. Its optional integration tests passed 10/10. Producer checks passed 32/32 groups across all four strategies, including business/outbox atomicity, exact IDs/bytes, disposal rollback, insert failure, deferred-constraint failure, pre-cancellation, an already-aborted transaction, observed lock-blocked cancellation and an empty outbox/business commit.

All eight isolated dispatch validation cells passed: four modes at concurrency four with 100-message 8 KiB payloads, plus their empty-poll controls. Every cell has five check groups; empty-case fencing is explicitly inapplicable. All eight confirmed-broker smoke cases passed. These checks do not simulate lost COMMIT replies, process crashes, network partitions, replicated broker failure or power loss.

.NET 10.0.14, Npgsql 10.0.3, RabbitMQ.Client 7.2.2, PostgreSQL 17.11 and RabbitMQ 4.4.0. Actual library migrations are applied; fsync, synchronous_commit and full_page_writes were verified on. Dedicated disposable databases and a durable classic RabbitMQ queue are used on one shared host.

Each isolated component comparison has a configured connection budget of 15 worker connections plus one observer. CommandPool retention is capped at four, at most one idle slot per command. Confirmed-delivery cases use separate 16-connection producer and dispatcher pools plus one observer, consistently across strategies. Results record actual quiescent session/retained-slot observations; these are not peak active sessions.

## Measurement method

Accepted samples run sequentially in fresh processes, shuffled within each independent repetition. Builds and correctness runs finish before the timing window. Every executable and dependency is hashed. The first producer screen uses three processes per cell, 10 warmup transactions and 60 measured transactions. Counter scopes include UoW creation, serialization, business UPDATE, insertion, commit and disposal. Message objects and deterministic identities are prepared outside the counters; full streamed verification happens after the measured block.

Isolated dispatch timing includes claim, filling preallocated completion-ID storage, completion, batch disposal and common lane scheduling. Reset/reseed, observer queries and verification are excluded. Full bytes are checked before and after measurement; identities, affected counts and persisted completion state are checked for every measured cycle. Warmup uses the same concurrency as measurement.

Rates for these component lanes use summed timed work, not sustained-arrival throughput. All-thread managed allocation includes driver/runtime/harness work. CPU is client-process CPU. WAL is server-global and may contain background writes. Producer history grows equally by operation index; dispatch rows are reset between cycles. Repeated ASCII payloads are highly compressible in PostgreSQL, so random-text controls are separate. Database and broker services stay running across cells; logical reset does not reset their caches, checkpoints or storage state. Three process-level repeats are the independent sample units; transaction observations are not independent trials. Short-run P95/P99 are diagnostic and are not pooled across processes. Whole-process retained heap/RSS is not exact pool memory.

## Results and decisions

### Producer: initial screen

Batch 100, 8,192 repeated text characters. Values are medians of three process-level means, with process ranges. All allocation means retain every measured operation, including bursts.

| Writer | Save ms/transaction | Mean managed B/message | Median transaction B |
|---|---:|---:|---:|
| array | 26.170 [23.096–32.702] | 391.3 [380.3–391.3] | 4,632 |
| copy | 22.467 [19.710–32.423] | 228.3 [222.6–393.1] | 5,192 |
| two-trip-array | 25.204 [24.060–33.939] | 397.2 [227.4–561.5] | 5,232 |
| one-trip-array | 19.687 [18.951–22.582] | 220.9 [220.4–559.8] | 5,056 |

The average-allocation ranking in this cell is dominated by occasional roughly 1–2 MiB operations. Most individual transactions allocate 4,632 B for actual Array, 5,192 B for COPY, 5,232 B for the paired two-trip adapter and 5,056 B for its one-trip adapter. The one-trip prototype saves 176 B/transaction against its matched control, but still allocates 424 B/transaction more than actual Array. The ordinary-operation diagnostic does not replace the full allocation means or remove the large bursts from the cost.

COPY had no universal timing win. For single-message 8 KiB text, Array mean save time ranged 4.021–4.723 ms versus COPY 4.904–6.048 ms in these processes. At batch 100/8 KiB, COPY and Array ranges overlap. The matched one-trip prototype improved mean save time in all three batch-100/8-KiB repetitions and its process-mean range did not overlap the two-trip control; this is a promising bounded latency result, not a production-tail or global-writer claim.

### Isolated dispatch storage

Median process-level mean managed allocation. The first three allocation columns are B/message; empty polling is B/poll. Typical quiescent session counts exclude the common observer. CP slot counts describe idle logical prepared slots, not all connections.

| Strategy | Batch 1 / 512 chars | Batch 1 / 8 KiB | Batch 100 / 8 KiB | Empty poll | Sequential sessions / CP slots |
|---|---:|---:|---:|---:|---|
| core | 3,622.4 | 4,292.1 | 144.8 | 1,893.0 | 1 / — |
| paired-explicit | 3,564.4 | 4,436.7 | 157.9 | 1,903.3 | 1 / — |
| paired-auto | 3,466.6 | 4,257.0 | 133.1 | 1,848.2 | 1 / — |
| commandpool | 2,193.8 | 2,771.6 | 118.6 | 1,212.5 | 2 / 2 |

CommandPool reduced isolated single-message allocation by about 35–39%, and empty-poll allocation by about 36%, against actual core. It did not eliminate driver/store allocation. Throughput order changed by workload with wide, overlapping ranges. Native automatic preparation supplied no consistent universal advantage over its matched explicit control. The production baseline is already explicitly prepared.

At four concurrent 100-message 8 KiB batches, default-retention mean allocation was roughly 9.3–9.8 KB/message across strategies, overwhelming the small command-level differences. CommandPool observed five quiescent server sessions and two retained logical slots, versus four native physical sessions in this concurrency scenario. The same configured maximum is not identical actual resource use.

### Confirmed delivery

All 48 initial fresh-process confirmed-delivery cells passed exact decoded receipt, identity and completion-count checks. The table is batch 100 with 8,192 text characters; throughput ranges are process-level means and overlap.

| Dispatch strategy | Messages/s, median [range] | Mean managed B/message |
|---|---:|---:|
| db-current | 717 [690–1,554] | 23,520 |
| db-explicit | 836 [557–1,370] | 23,786 |
| db-auto | 854 [703–1,443] | 23,095 |
| db-command-pool | 932 [917–1,202] | 23,436 |

The isolated CommandPool allocation saving did not establish a consistent end-to-end throughput win. Producer, broker and fresh consumer decoding dominate much of the complete-operation allocation. These component and delivery percentages cannot be added. Single-message confirmed results likewise varied too much to select a global default.

### COPY batch size, entropy and larger payloads

Actual Array versus actual COPY save times, ms/transaction; medians and ranges of three process-level means. Extension cells use 20 measured transactions, entropy cells 60, and large cells 10; matched strategies use identical counts within each row.

| Batch | Text | Array ms | COPY ms |
|---:|---|---:|---:|
| 16 | 512 repeated chars | 5.201 [4.178–5.839] | 7.072 [4.363–9.342] |
| 16 | 8,192 repeated chars | 6.710 [5.871–9.855] | 5.703 [5.654–7.775] |
| 1000 | 512 repeated chars | 51.896 [43.030–59.720] | 53.023 [44.913–54.934] |
| 1000 | 8,192 repeated chars | 192.224 [170.139–894.105] | 130.565 [111.802–314.207] |
| 100 | 8,192 seeded base64 chars | 60.422 [40.358–695.926] | 59.488 [37.353–60.137] |
| 100 | 131,072 repeated chars | 226.026 [196.041–257.302] | 153.324 [141.782–265.363] |

COPY has promising bulk/large-payload medians, but its ranges overlap Array and some repetitions contain severe pauses. Random-text batch-100 results were essentially tied at the median, with large variation. The one-trip paired prototype was faster for that entropy control (40.778 ms versus 54.178 ms), while at 128 KiB text it was slower at the median (224.830 versus 212.008 ms). There is no universal crossover threshold or basis to auto-select COPY/one-trip from this matrix.

Large producer allocation averages remain burst-sensitive: at batch 100/128 KiB, process medians were approximately 49,338 B/message for Array and 33,097 for COPY, but the paired two-trip and one-trip adapters were both about 16,310. These are complete means, not proof that the wire protocol intrinsically allocates those payload-sized amounts. A separate allocation trace is needed to attribute the bursts; no producer-native-allocator change follows from them.

At isolated dispatch batch 100/128 KiB, actual core and CommandPool were 2,328 [2,315–2,460] and 2,171 [1,965–2,559] messages/s respectively; their ranges overlap. Allocation means were 457 and 369 B/message. Larger payloads do not establish a CommandPool throughput advantage.

### Shared-pool retention: same-binary controls

This follow-up interleaves fresh processes with the runtime setting unset versus 256 arrays per partition. No setting is persisted. It uses four concurrent lanes, batch 100, 8,192 text characters, 10 warmups and 60 measured bursts per process, with identical executables and connection budgets.

| Strategy | Default mean B/message | Capacity 256 mean B/message | Default warm live MiB | Capacity 256 warm live MiB |
|---|---:|---:|---:|---:|
| core | 8,897.5 | 145.0 | 4.29 | 8.53 |
| paired-explicit | 8,664.9 | 134.4 | 4.29 | 8.54 |
| paired-auto | 10,100.7 | 143.1 | 4.28 | 8.54 |
| commandpool | 9,124.4 | 186.7 | 4.31 | 8.56 |

For actual core, the mean-allocation reduction is about 98.4%, with approximately 4.2 MiB more whole-process live managed memory after warmup. This is a real store-workload result, extending the earlier synthetic pool-capacity probe. It is not exact pool-only memory attribution or a zero-allocation claim. CommandPool still changes command/connection allocation after the shared payload churn is removed; its default one-idle-slot-per-command policy was not retuned for four lanes.

A final same-binary control exercises the existing `group-p32-overlap` pipeline: four 100-message producer transactions, four concurrent batches, publish parallelism 32, four channels, compatibility producer, JSON and exact decoded confirmed receipt. The connection string fixes producer/dispatcher pools at 16 each, plus one observer. There are three fresh processes per setting, each with 10 warmups and 20 measured 400-message groups.

| Runtime retention | Mean managed B/message | Messages/s | Observed sample P95 group ms |
|---|---:|---:|---:|
| Default | 35,410.0 [35,171.7–35,515.6] | 2,093 [1,696–2,116] | 238.7 [229.5–550.9] |
| 256 per partition | 21,723.1 [21,632.9–21,866.3] | 2,176 [426–2,222] | 214.3 [207.0–4,606.7] |

Confirmed-delivery allocation fell about 38.7% at the median, from 35.4 KB to 21.7 KB/message. Throughput and tails did not establish a reliable improvement: one tuned process had a 4.61-second observed P95 group latency, versus about 0.21 seconds in its other two processes. The cause of that pause was not established, so neither its exclusion nor attribution to the setting is justified. Group latency covers 400 messages; these short samples are not individual-message latency or credible production tails.

The setting tested is:

```text
DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION=256
```

It applies process-wide and can retain more memory across other size buckets/workloads. This makes it a workload-specific allocation candidate with a measured memory tradeoff, not a repository or deployment default.

### Decisions

- Keep COPY and CommandPool opt-in. COPY deserves bulk/large-payload trials; current Array remains a useful low-fixed-allocation baseline.
- Keep explicit preparation in the current store. The paired native-auto controls did not demonstrate a consistent whole-application advantage.
- Treat one-trip INSERT+COMMIT as a latency prototype. Improve its extra fixed allocation and test lost replies/uncertain commit before integrating it into a production UoW.
- Investigate actual shared-pool churn before adding a native allocator. The retention control produced the strongest allocation result here, including confirmed delivery, but needs a stable-runner latency/mixed-payload memory validation before rollout.
- Keep producer megabyte bursts visible in allocation means. Trace their allocation sites next; this experiment does not identify their cause.

All 258 accepted fresh-process samples completed without skipped cells or failed verification. The [curated aggregate CSV](data/copy-commandpool-2026-11-04.csv) preserves all cell-level medians/ranges for throughput, allocation, observed quantiles, client CPU and server-global WAL. It includes the full means rather than trimmed allocation results. Initial component screens use 60 producer transactions or 100 dispatch cycles per process; empty polls use 100, concurrency/pool controls 60 bursts, and large dispatch 20 cycles. Initial confirmed-delivery cells use 40 groups per process.

## Reproduction

See the tracked [producer harness](../../benchmarks/Outbox.ProducerComparison/README.md), dispatch harness, [confirmed-delivery stage](../../benchmarks/Outbox.Tuning/README.md), and [fresh-process runner](../../benchmarks/Outbox.Tuning/run-database-comparison.py).

Raw data, executable/package/source/image hashes, schema evidence and logs are under ignored `artifacts/copy-commandpool/` and `artifacts/database-comparisons/`. These workspace artifacts are not published PR attachments; the tracked report and curated aggregate CSV summarize the measured values, and the tracked harnesses provide reproducible source. Original runner source is retained under `runner-source-v1/` for manifests captured before targeted-filter/runtime-control options were added; per-run source and executable hashes identify each version. The previous 232-test clean regression result belongs to unchanged production code; this benchmark round has the separate build/correctness gates above.

Both public/core-only benchmark builds also passed without CommandPoolFeed; their dependency manifests contain no private CommandPool packages. The three existing core XML-comment warnings remain. No production/test source changed during this round.
