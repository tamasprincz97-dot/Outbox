# Benchmark plan for 512 B to 16 KiB messages

Design for the next Outbox benchmark pass, 2026-12-03. The maximum is 16,384 bytes on the axis being tested. This is the size policy for follow-ups to the [faster-variant reevaluation](faster-variant-reevaluation-2026-12-03.md). It updates the scope of the earlier [measurement plan](measurement-plan-2026-12-02.md) for product decisions. The archived experiments remain available for reproducing historical observations.

## Size grid

| Pass | Target sizes | Purpose |
| --- | --- | --- |
| **First pass** | **512 B, 1, 2, 4, 8, 12, 16 KiB** | Preserve the comparison anchors and expose trends across the full range. Start with **512 B, 2, 4, 8, 16 KiB** for the most expensive runs. |
| **Completion and TOAST** | **1.5, 1.75, 2.25, 2.5, 3, 5, 6 KiB**, plus the bounding first-pass cases | Find the crossover for each payload shape and layout. Choose the most useful adjacent points after recording actual PostgreSQL placement. |
| **Mixed-size validation** | **1, 4, 8, 16 KiB** | Reuse a single manifest of messages. Run it in seeded shuffled order and in runs of one size to expose head-of-line delay, buffer reuse and retention effects. Derive frequencies from a real histogram when available, or label an evenly weighted mix as synthetic. |

### What the size means

- **Event bytes** are the compact UTF-8 bytes from the reference System.Text.Json serialization. Use these buckets for writer, codec, completion and layout decisions. Give every codec the same logical event. Record its serialized output size before and after application compression.
- **Stored bytes** are the logical bytes sent to PostgreSQL, the physical bytes returned by `pg_column_size(content)`, and whether `pg_column_toast_chunk_id(content)` is present. Read these from the payload table for each layout. PostgreSQL's normally 2 kB threshold applies to the **row**, and compression and other columns can change placement. The `DeleteInline` selector uses stored payload bytes, so record the selector result and actual placement independently. [PostgreSQL 17 TOAST](https://www.postgresql.org/docs/17/storage-toast.html) · [Size and placement functions](https://www.postgresql.org/docs/17/functions-admin.html#FUNCTIONS-ADMIN-DBSIZE)
- **Wire bytes** are the delivered transport body, including a MassTransit envelope when used. Record headers separately. In the wire-size sweep, calibrate each route to at most 16 KiB. For a common-event end-to-end comparison, use the same event across routes and size it to fit the largest envelope. Calibrate with the actual publishing route and type URNs: the archived envelope fixture used an empty type array. Run 512 B in the raw lane when a representative envelope cannot fit that bucket.
- Use two fixture families with stable seeds: structured order-like events with lists and realistic fields, and varied JSON with compact opaque IDs or high-entropy fields. Use actual domain shapes or sanitized fixtures when available. Reserve repeated-character and random-filler controls for mechanism checks. Prebuild inputs and record their hashes, event and wire byte distributions, and content encodings. Time serialization only in lanes whose boundary includes it.

## Evidence already in the range

| Region | What the archive establishes | What the next pass should answer |
| --- | --- | --- |
| **512 B** | The quiet Linux complete lane measured **1.067 ms** for `DeleteMessage` and **1.823 ms** for `MarkProcessed` per batch of 100. | Carry the exact cell forward as a control, then test how quickly the gap closes with increasing size. [Linux comparison](experiments-2026-11-12-pr10.md#a1-princz-delete-and-princz-split-rows) |
| **1–4 KiB** | E12's SingleTable marking/deleting WAL was **2,719/1,452 B per message** at 1 KiB and **3,290/1,744 B** at synthetic inline 4 KiB JSON. The structured archive had **2,549 B** of bare JSON that stored as **1,618 B inline**, and **4,806 B** that stored as **2,757 B out of line**. | Compare structured and high-entropy events at matched application sizes. Locate both the physical TOAST transition and the measured completion crossover. [E12](experiments-2026-11-10-e12.md) · [Envelope and storage observations][envelope] |
| **8 KiB** | Quiet Linux favored marking over deletion in the complete lane, **1.765 vs 2.635 ms** per batch of 100. The writer comparison favored Batch over Array at this size on one workstation. | Repeat across **6, 8 and 12 KiB** with the same fixture families. Include `DeleteInline` and confirm where the writer ranking changes. [Linux comparison](experiments-2026-11-12-pr10.md) · [Producer comparison](comparison-2026-11-11.md) |
| **12–16 KiB** | The largest archived structured fixture in this range is **9,360 B bare / 15,631 B enveloped**. E14 supplies storage and WAL evidence at a nominal 16 KiB input, with actual serialized sizes above 16 KiB and noisy rate measurements. | Measure exact 12 and 16 KiB anchors on the declared axis. This range needs comparable writer, completion and wire measurements. [Envelope fixtures][envelope] · [E14](experiments-2026-11-11-e14.md) |

## Benchmarks to add or extend

| Benchmark | Comparison and size selection | Decision and measurements |
| --- | --- | --- |
| **Writer crossover** | Actual Array, Batch and Copy. Use commit sizes **1, 10, 100** in the first-pass grid. Use durable commits, the same serializer, business write and schema. Test added DB RTT separately at **2, 8 and 16 KiB** after the localhost screen. | Give size- and commit-specific writer guidance. Report p50/p95/p99 commit latency, messages/s, bytes allocated/message and WAL/message. Compare `CommitWithInsert` only with the corresponding two-trip Array or Batch arm, after the writer comparison. |
| **Completion crossover and cleanup** | Start with SingleTable, `MarkProcessed`, `DeleteMessage`, and `DeleteInline`. Screen the first-pass grid in both fixture families. Retest the crossover and endpoints on Split. Repeat candidates in an insert → dispatch → cleanup cycle with the same retention and checkpoint settings. | Identify which modes lead by payload, placement and history requirements. Report claim, save and cleanup latency separately, plus lifetime WAL, heap/TOAST bytes and the fraction `DeleteInline` actually deletes. |
| **Codec threshold** | Compare generated and reflection STJ, plain MessagePack, MessagePack LZ4 and one dictionary Zstd arm on the same logical events. Keep training fixtures separate from measured fixtures. Measure encode and decode separately across the first-pass grid. If compression becomes useful, test the threshold around the observed crossover. | Pick workload guidance using warm CPU, output bytes, allocated/promoted bytes and a real broker confirmation slice at **2, 4, 8 and 16 KiB**. Compare cached versus fresh-process startup separately when it matters. Test legacy JSON decode with the actual fallback. |
| **Wire and broker curve** | Compare RabbitMQ raw vs compact Outbox MassTransit wire format vs native MassTransit on the same event and matched routing/fan-out. Calibrate a separate exact-wire-size raw lane at **512 B, 2, 4, 8, 12, 16 KiB**. At **4 and 16 KiB**, add the Kafka or NATS comparison on equivalent configurations within that transport. | Identify where serialization/envelope CPU and wire bytes dominate broker confirms. Record body/header bytes, confirms, CPU, throughput, allocations and p99. Compare delivery semantics within each series. |
| **Concurrency and byte budget** | RabbitMQ at **512 B, 4, 8 and 16 KiB**. Screen publish parallelism **16/32/64** at one concurrent batch, then batches **1/2/4** at parallelism 16. Confirm the useful combinations only. Compare a fixed batch of 100 with batches capped at a **512 KiB payload budget** as a benchmark control. At 16 KiB this is 32 rows, versus 100 rows and **1.56 MiB** in the fixed-count case. Include one matched broker stall at **4 and 16 KiB**. | Separate higher broker utilization from the cost of holding more bytes and row locks. Report confirm p99.9, transaction hold time, peak owned payload bytes, duplicates and retry charges. Apply the A2/A3 and B9/B11 criteria to any change in defaults. |
| **Mixed-size interference and buffer retention** | At matched offered load, enqueue the same **1/4/8/16 KiB** multiset shuffled and in size runs. Include a separate case with a 16 KiB confirm held while ordinary events arrive. Pair plain/dedicated dispatch sources only in the read-latency run, and compare the default read buffer with the larger buffer only at **4/8/16 KiB**. | Collect per-size delivery p95/p99, queue growth, memory retained after a burst, and the latency of small messages behind a slow large message. Use this to prioritize read-buffer and lane changes, including the practical-size replacement for the old A12 run. |

## Run order and harness coverage

1. **Calibrate**, then produce one manifest keyed by fixture family, logical event size and transport. Record byte measurements outside timed sections. The exact-byte read/complete and raw publisher screens can already run. The commands below use the benchmark-only services from the [comparison harness guide](../../benchmarks/Outbox.Comparisons/README.md#run). Use a disposable database.
2. **Screen** with three randomized, paired repeats per cell, including A/A controls, on a quiet Linux host with Server GC enabled and verified in the harness output. Hold runtime, broker versions and durability, database settings, payload seed and topology fixed. Keep noisy or shared-host results as leads.
3. **Confirm** the crossover brackets and candidates with a preselected fresh-process repetition budget, at least five paired repeats to start. Publish the paired ratios and their spread. Record enough real confirms for p99.9, aiming at **at least 100,000 per compared cell** across repeats, and report when this is unavailable. Test equal offered loads as well as closed-loop capacity. For latency-sensitive comparisons, use the same accepted input rate for both arms and mark where the queue cannot keep up.
4. **Record separate winners** for throughput, latency, CPU, allocation and WAL. Confirm an apparent win only when its practical effect exceeds the observed A/A variation for that metric and respects the fault or compatibility criteria for that case. Report the measured bracket when no stable universal threshold exists.

```bash
# From the repository root on the benchmark host, with its disposable services running.
sizes=512,1024,2048,4096,8192,12288,16384
outbox_results=artifacts/benchmarks/message-sizes

DOTNET_gcServer=1 \
OUTBOX_COMPARISON_STORAGE_PAYLOADS="$sizes" \
OUTBOX_COMPARISON_LIBRARIES=Princz,Princz-delete,Princz-deleteinline,Princz-split \
dotnet run -c Release --project benchmarks/Outbox.Comparisons -- \
  --storage --samples 5 --iterations 20 --output "$outbox_results/storage-screen"

DOTNET_gcServer=1 \
OUTBOX_COMPARISON_PAYLOADS="$sizes" \
OUTBOX_COMPARISON_PUBLISHERS=RabbitMQ.Client-confirmed-raw-p16,RabbitMQ.Client-confirmed-raw-batch-p16 \
dotnet run -c Release --project benchmarks/Outbox.Comparisons -- \
  --publishers --samples 5 --iterations 20 --output "$outbox_results/rabbit-publisher-screen"
```

These are synthetic controls at the exact sizes in `sizes`. Use the fixture-backed runs for recommendations. The storage screen's existing Split row represents Split with marking. The full completion/layout crossover needs fixture-backed Split delete and inline arms. Retain the current allocation-gate grid when running the existing gates.

| Harness | Existing capability | Work for the full design |
| --- | --- | --- |
| [Outbox.Comparisons](../../benchmarks/Outbox.Comparisons/README.md) | Configurable exact-size publisher and storage screens. First-pass selectors cover standalone Kafka MessagePack, PostgreSQL PGLZ versus LZ4 followed by RabbitMQ p16, and the real Array, Batch and Copy writers. | Add matched Split completion arms, per-message confirm records, and byte-budgeted, paced mixed-size runs. |
| [ProducerComparison](../../benchmarks/Outbox.ProducerComparison/README.md) | Specialized one-trip adapter controls. The first-pass real writer and MessagePack comparisons run in Outbox.Comparisons. | Reuse the comparison's exact fixtures when attribution requires paired one-trip runs. |
| [CodecComparison](../../benchmarks/Outbox.CodecComparison/README.md) | Default reference JSON grid from 512 B to 16 KiB, actual bytes per codec, generated and reflection JSON arms, and separate warm encode and decode measures. | Add structured domain fixtures and a dictionary Zstd arm if the first results justify that comparison. |
| [EndToEnd](../../benchmarks/Outbox.EndToEnd/README.md) | Exact encoded bodies, real producer transaction and dispatcher, broker delivery, transactional inbox/business write, and acknowledgement after commit. | Add paced load, mixed sizes, worker or partition concurrency and matched fault scenarios after the first pass. |
| [E12](../../benchmarks/Experiments/e12-split-layout/README.md) | Layout, completion, retry and storage-lifecycle harness with named payload profiles. `--payloads` filters that catalog. | Add fixture profiles for the selected byte bands, including the actual mixture. Keep the existing stage and lifecycle counters. |

### Focused checks outside the service matrix

- The `uuid-order` command sends ByteAether's production UUIDs, Cysharp's `ToGuid()` values and Guid v7 to PostgreSQL for actual `ORDER BY uuid`. PostgreSQL 17.11 returned zero adjacent decreases and zero inserts below the previous maximum for each generator over 4,096 distinct millisecond timestamps spanning a 32-bit timestamp carry. This checks timestamp ordering for these encodings. A paired test of index and insert cost remains open.
- The codec runner verified exact serialized length and a complete decode at all seven points with reflection and source-generated JSON. This was one randomized pass with the deterministic high-entropy fixture. The encode timings changed direction across sizes, so it serves as coverage for the size ladder and the startup context API.
- `async-lock-check` verified the ported ProtoPromise lock's FIFO handoff, cancellation, 1,000 release races and reuse. In the Windows interleaved screen, P06 took 14.16 ns for one uncontended acquire/release with the port and 18.39 ns with `SemaphoreSlim`. With 15 waiters, the 16-acquire sequence took 530.43 vs 528.63 ns, and allocated approximately 0 vs 1,320 B above harness overhead. In N26 with a yield while holding the lock, the port beat `SemaphoreSlim` at 4 and 8 loops. The existing `OwnSendLock` was faster than the port in both cases and had similar allocations. Keep both pooled candidates benchmark-only pending a paired Linux and native RabbitMQ run.
- The RabbitMQ p16 layered publisher screen sent 8 KiB JSON in batches of 100, in separate Windows processes ordered pooled `ValueTask`, `async Promise`, `async Promise`, pooled `ValueTask`. Across four samples per arm, the medians were 8,402 and 8,488 msg/s, and the ranges were 8,065–8,588 and 6,850–10,039 msg/s. Median process allocation per batch was 106,630 and 89,253 B, with outlying samples in both arms. This measures the forced two-layer path. Keep the allocation lead for the quiet Linux check.

```bash
# Point OUTBOX_UUID_PROBE_CONNECTION at the disposable PostgreSQL instance.
dotnet run -c Release --project Princz.Outbox.Benchmark -- uuid-order
dotnet run -c Release --project Princz.Outbox.Benchmark -- async-lock-check
dotnet run -c Release --project Princz.Outbox.Benchmark -- counters --filter P06 --time-only
dotnet run -c Release --project Princz.Outbox.Benchmark -- counters --filter N26 --time-only
```

## First local service pass

The checks below ran on the same Windows host with local Docker services. Each cell has three samples. The producer and publisher rows used fixed arm order. The PostgreSQL compression comparison shuffled its two arms per sample. Batch latency includes the whole batch. These checks identify candidates for a paired follow-up on Linux.

| Workload | Median throughput | Other observation |
| --- | ---: | --- |
| RabbitMQ publisher, p16, 8 KiB JSON, batch 100 | 7,102 msg/s | Batch p95 27.59 ms. |
| Kafka publisher, p16, 4,096 B MessagePack and 4,101 B JSON, batch 100 | 10,154 vs 11,740 msg/s | Batch p95 11.76 vs 9.93 ms. Both consumers fully decoded the payload. |
| PostgreSQL claim/read → RabbitMQ p16 → outbox completion and arrival, 8 KiB JSON, batch 100 | 4,843 PGLZ vs 5,148 LZ4 msg/s | Sample ranges overlapped. All 2,000 footprint rows per arm used the intended compression and were external TOAST. Mean stored body size was 2,854 B for PGLZ and 3,038 B for LZ4. The RabbitMQ body remained 8 KiB JSON. |
| PostgreSQL insert and commit, 4,096 B MessagePack, batch 1 | Batch 627 · Array 592 · COPY 523 msg/s | All three writers passed rollback and payload checks. |
| PostgreSQL insert and commit, 4,096 B MessagePack, batch 100 | Batch 12,351 · Array 10,739 · COPY 11,759 msg/s | Batch and COPY sample ranges overlapped. Batch allocated the least in this workload. |

### End to end

The counts below are one run per cell on Windows with local Docker services, .NET 10.0.15 and Workstation GC. Each run used 100 warmup messages, 1,000 measured messages, producer batches of 100, a publish window of 16, one consumer and synchronous PostgreSQL commits.

| Route and exact encoded body | Producer commit rate | Inbox business commit rate | Insert to business p50 / p95 / p99 | Consumer completion boundary |
| --- | ---: | ---: | ---: | --- |
| RabbitMQ, generated JSON, 8 KiB | 4,808 msg/s | 471 msg/s | 1,012 / 1,827 / 1,911 ms | RabbitMQ ack submission |
| Kafka, MessagePack, 4 KiB | 6,543 msg/s | 344 msg/s | 1,472 / 2,686 / 2,818 ms | Kafka offset commit reply |

Both runs verified 1,000 distinct measured IDs in processed outbox rows, inbox markers and business rows. They observed zero duplicates through the last first-time acknowledgement. Both broker and codec pairs also passed at exactly 512 B and 16 KiB. Producer throughput measures producer commits while the pipeline is active. The business rate includes draining the resulting backlog. Each route uses its own exact-body fixture and broker acknowledgement semantics. The next comparison should vary consumer concurrency, then isolate per-delivery versus batched Kafka offset commits while preserving the database commit-before-ack ordering. Run those comparisons at matched offered loads before drawing conclusions about tail latency or changing broker or writer defaults.

[envelope]: https://github.com/tamasprincz97-dot/Outbox/blob/8599cf453b69349b7c8a8b58b4e6557873d6bb79/docs/performance/session-data-2026-12-03/research/envelope-4-8kb.md
