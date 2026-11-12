# PR #10 against main: which items to keep (2026-11-12)

PR #10 implements the items of [the 2026-11-11 plan](../superpowers/plans/2026-11-11-overtake-remaining-lanes.md). This
is the measurement of each item's gate on one quiet Linux host, and a verdict per item. The CI runs of the same gates
are in [decision-gates-2026-11-12.md](decision-gates-2026-11-12.md); the two agree on C1, C2, E1 and A1.

A verdict here is a recommendation. The owner decides.

## Setup

- **Host:** a KVM virtual server, 2 vCPU (AMD EPYC 9645), 3.9 GB RAM, Linux 6.12, .NET SDK 10.0.404. PostgreSQL 17.11
  (`postgres:17-alpine`) and RabbitMQ 4.4.0 (`rabbitmq:4-alpine`) run in Docker on the same host, on localhost.
- **Quiet, with one exception:** during rounds 1 to 3 of the comparison lanes another session installed tools on the
  host. Rounds 4 to 10 alone give the same verdict for every item; where a number moves, the text says so.
- **Builds:** base is `main` at `07a1aab` plus one harness line (a `PrinczDispatcher-p16` row in
  `BrokerComparison.cs`, so the default parallelism has a base number). PR is `a65bb8d`; its library change is `1f3f6fd`.
  **That is before the window fix `ea2feda`.** The `-permessage` rows below went through the old window; see "Not
  measured" for what two rounds on the fixed code showed.
- **Database for the lanes:** `postgres:17-alpine` with default settings (`max_wal_size=1GB`, 128 MB of shared buffers).
  Its log shows 26 checkpoints started by WAL volume and 2 by time, so the lanes ran across forced checkpoints. Both
  builds saw the same. `benchmarks/compose.yml` now starts the database with settings that avoid this (last section).
- **Comparison lanes:** 10 rounds. A round runs each lane once per build with `--samples 1`, and the build order
  alternates from round to round. So every cell has 10 samples per build, from 10 processes. Iterations per sample: process
  200, inbox 100, publishers, storage and broker 50.
- **Cells** are median [min-max]. The plan's rule is that a gap counts when the ranges do not overlap. Where a control
  ran in the same process as its candidate, the tables also give the ratio per round, which removes the drift between
  rounds; it is extra evidence, not the rule.
- **Network delay:** `tc qdisc ... netem delay` on the PostgreSQL container's interface. It delays the server's replies,
  so "0.5 ms" below is one database round trip of about 0.66 ms where localhost has 0.04 ms.
- **Rows whose code did not change move between the builds** in the storage and inbox lanes: `EricksonLopez` completes
  1.2x faster in the PR build, `Wolverine-store` is 1.3x slower. The PR build runs more rows in the storage lane, and in
  the inbox lane its changed Princz row runs first in the same process. Why the unchanged rows move was not
  investigated. So in these two lanes only a control from the same process is evidence.
- Two vCPUs for the client, the database and the broker make absolute rates low and client CPU expensive. Read the
  numbers as base against PR on this host.

## Summary

| Item | Gate | Verdict |
|---|---|---|
| A1 delete and split rows | Met on medians; level with Wolverine, ahead of Erickson | Keep |
| A2 fillfactor on the churn table | Gate to ship not met; gate to close met: the reason is written down | No fillfactor by default; 70 is an option for rows near 1 KiB |
| B1 in-flight window in the dispatcher | Met as the plan words it. By the branch's per-round rule the process lane is ahead of the base in 6 of 10 rounds at 512 B and 10 of 10 at 8 KB | Keep |
| C1 batch publish path | Not met: parallelism 16 reaches 0.8x of the old parallelism-64 rate | Owner's call: less allocation, no gain at the default parallelism |
| C2 save and next claim in one round trip | Not met: 1.09x with one lane at a 0.66 ms round trip, the gate asks 1.10x | Drop, unless the database is 1.5 ms or more away |
| D1 split of the one-message read | Met (it is a write-up) | Nothing to change in the library |
| E1 duplicate returns before its rollback | Met with a network between client and database; no gain on localhost | Keep if the inbox lane is published |

## A1: `Princz-delete` and `Princz-split` rows

Complete lane, PR build, milliseconds per operation (lower is better).

| Row | 512 B x 100 | 8 KB x 100 | 512 B x 1 |
|---|---|---|---|
| Princz-delete | 1.067 [0.886-1.538] | 2.635 [2.181-3.339] | 0.522 [0.411-0.761] |
| Wolverine | 1.222 [0.983-1.443] | 2.910 [2.636-4.032] | 0.577 [0.453-0.669] |
| Princz-split | 1.354 [1.243-1.689] | 1.517 [1.330-2.849] | 0.494 [0.439-0.774] |
| EricksonLopez | 1.671 [1.399-1.994] | 3.229 [2.885-3.657] | 0.848 [0.763-1.132] |
| Princz (MarkProcessed) | 1.823 [1.742-2.096] | 1.765 [1.450-2.080] | 0.621 [0.519-0.701] |

- Per round at 512 B x 100, `Princz-delete` was faster than Erickson in 10 of 10 rounds (1.54x) and faster than Wolverine
  in 7 of 10 (1.11x, 0.82 to 1.34). Against Wolverine that is a tie.
- At 8 KB the order turns: MarkProcessed is the fastest completion and delete is 1.5x slower than it. A delete has to
  remove the TOAST chunks; the update leaves them alone.
- End to end, `PrinczDispatcher-p64-delete` reaches 17,923 [13,296-19,134] msg/s at 512 B x 100 against 13,728
  [10,236-15,240] for `-p64`, and 8,731 against 9,826 at 8 KB.

**Verdict: keep.** The rows are harness only. The gate (delete at or below Wolverine and Erickson at 512 B x 100) holds
on medians. Do not publish delete as faster than Wolverine; publish it as level.

## B1: in-flight window run by the dispatcher

Process lane, batch 100.

| Row | Build | 512 B msg/s | 512 B B/batch | 8 KB msg/s | 8 KB B/batch |
|---|---|---|---|---|---|
| Princz | base | 1,701,559 [1,159,849-2,025,014] | 1,182 [1,168-1,223] | 1,078,446 [864,034-1,711,806] | 1,365 [1,168-1,591] |
| Princz | PR | 1,961,337 [1,799,400-2,058,845] | 688 [688-688] | 1,710,934 [1,556,556-1,812,631] | 688 [688-688] |
| Wolverine-envelope | PR | 1,040,970 [872,841-1,163,974] | 189,600 | 859,861 [781,084-974,048] | 957,600 |
| SlimMessageBus-replica | PR | 857,725 [802,346-889,274] | 118,400 | 753,814 [670,196-826,202] | 1,654,400 |

End to end at 512 B x 100, parallelism 16: base 7,808 [7,219-8,995] msg/s, PR with per-message publishing (the
`-permessage` twin, which is B1 without C1) 8,152 [6,340-10,026].

- Throughput, 512 B: the ranges overlap (PR was faster in 6 of 10 rounds, 1.18x). What changed is the spread: the PR's
  slowest sample is 1.80M, the base's is 1.16M.
- Throughput, 8 KB: PR faster in 10 of 10 rounds, 1.63x.
- Allocation: 1,182 to 688 B per batch, ranges apart, the same number in every sample.
- End to end at 8 KB and parallelism 64, the twin is 1.32x the base (10 of 10 rounds), so B1 is also where the PR's
  large-payload gain comes from.

**Verdict: keep.** All three clauses hold: at or above 1.1M msg/s at 512 B (lowest sample 1.80M, above Wolverine's
highest of 1.17M), allocation not above 1,168 B, end to end at parallelism 16 not below the base.

## C1: batch path in the RabbitMQ publisher

Publishers lane, msg/s at batch 100. `raw-batch-p16` and `raw-p16` are new rows and exist only in the PR build.

| Row | Build | 512 B | 8 KB | 51 KB | 512 B B/batch |
|---|---|---|---|---|---|
| raw-p16 | PR | 17,936 [14,995-24,139] | 12,717 [11,324-14,201] | 7,484 [6,885-8,285] | 213,513 |
| raw-batch-p16 | PR | 20,424 [14,003-24,075] | 14,613 [12,316-16,667] | 8,428 [6,977-9,526] | 180,115 |
| raw-p64 | base | 25,031 [22,012-30,429] | 17,873 [14,498-19,719] | 8,483 [7,607-8,803] | 269,876 |
| raw-p64 | PR | 26,881 [23,845-29,244] | 18,720 [15,775-21,357] | 8,956 [7,211-9,731] | 265,312 |

End to end, msg/s at batch 100. The `-permessage` twin runs in the same process as its batch row.

| Row | Build | 512 B | 512 B B/batch | 8 KB |
|---|---|---|---|---|
| p16 | base | 7,808 [7,219-8,995] | 205,481 [205,108-210,035] | 6,080 [5,424-6,273] |
| p16-permessage | PR | 8,152 [6,340-10,026] | 208,047 [204,651-216,893] | 5,626 [5,262-7,038] |
| p16 (batch) | PR | 8,486 [7,384-10,308] | 187,995 [184,977-189,567] | 5,960 [5,183-6,751] |
| p64 | base | 11,529 [9,152-13,071] | 271,507 [267,999-276,739] | 7,501 [5,503-8,216] |
| p64-permessage | PR | 12,041 [9,589-13,555] | 267,702 [264,448-272,019] | 9,617 [8,487-11,028] |
| p64 (batch) | PR | 13,728 [10,236-15,240] | 193,469 [191,320-197,541] | 9,826 [7,797-11,161] |

- **The gate fails.** `raw-batch-p16` reaches 0.79x of `raw-p64` in the same process at 512 B (below it in 10 of 10
  rounds) and 0.81x at 8 KB. Only at 51 KB are they level.
- Against its own control, the batch path is ahead by 1.06x at 512 B (7 of 10 rounds), 1.11x at 8 KB (9 of 10) and 1.09x
  at 51 KB (10 of 10). Every pair of ranges overlaps.
- End to end at the default parallelism 16 the batch row and its twin are level (1.05x, 6 of 10 rounds, at 512 B; 0.99x
  at 8 KB). At parallelism 64 and 512 B the batch row is 1.11x its twin (9 of 10 rounds; 1.07x in rounds 4 to 10); at
  8 KB it is level.
- Allocation is the one gap whose ranges are apart: 10% less per batch at parallelism 16 and 28% less at 64 (512 B).
- The plan wanted C1 to lift the default parallelism to the rate of 64. It does not. The number of confirms in flight
  still sets the rate: base `p64` is 1.48x base `p16`, and no code is needed to get that.

**Verdict: gate not met; the owner decides.** C1 buys 10 to 28% less allocation per batch and about 1.1x at parallelism
64 with small messages. It costs about 290 lines in the publisher and one behaviour change: a message that closes the
channel interrupts up to `PublishParallelism` messages of its batch. If the aim is a faster default, a higher
`PublishParallelism` gives more than C1 does, at the price E3 measured: as many duplicates after a broker stall as the
window is wide. The gate's stall clause (E3) was not run here.

## C2: save and next claim in one round trip

`Outbox.Tuning --stage chain`, PR build: 8 batches of 100 messages of 512 B drained in one go, real RabbitMQ, 8 samples
of 20 iterations per arm, arms interleaved inside one process. `unchained` is the control (`UnchainedStore`).

| Database delay | Lanes | Chained msg/s | Unchained msg/s | Chained / unchained per sample |
|---|---:|---|---|---|
| none | 1 | 5,856 [4,814-6,232] | 5,957 [5,596-6,593] | 0.99 [0.78-1.07], ahead in 4 of 8 |
| none | 4 | 7,722 [6,916-8,412] | 7,630 [6,945-8,205] | 1.02 [0.96-1.09], ahead in 5 of 8 |
| 0.5 ms | 1 | 5,346 [4,354-5,847] | 5,017 [4,464-5,329] | 1.09 [0.82-1.16], ahead in 6 of 8 |
| 0.5 ms | 4 | 6,749 [6,474-7,032] | 6,533 [6,288-7,031] | 1.03 [0.96-1.12], ahead in 5 of 8 |

- On localhost the arms are level, with the same allocation and WAL per message. The chain costs nothing.
- With a round trip of 0.66 ms the chained drain is 1.09x with one lane and 1.03x with four. Every pair of ranges
  overlaps, and the gate asks for 1.10x.
- The arithmetic agrees with the measurement. A batch of 100 takes 13 to 15 ms here, 10 ms of it the publish. One saved
  round trip of 0.66 ms is 4 to 5% of that. The gate's 10% needs a round trip of about 1.5 ms, or a faster publish.
- The gate's other clause is a test, `OutboxChainedReadTests.ClaimFailingAfterTheCommit_ReportsTheSaveAsCommitted`.

**Verdict: gate not met.** The chain does no harm and helps in proportion to the database's distance. It adds
`SaveAndReadNextAsync` to the store contract. Keep it only if the deployment has a round trip of 1.5 ms or more; that
case was not measured (1 ms and 2 ms were planned and not run).

## D1: where a one-message read spends its time

`Outbox.Tuning --read-split`, 2,000 reads, medians in milliseconds.

| Database delay | Data source | Read | Empty round trip | Claim on the server | Client remainder | Rollback on dispose | Read p95 |
|---|---|---:|---:|---:|---:|---:|---:|
| none | plain | 0.181 | 0.039 | 0.041 | 0.100 | 0.079 | 0.339 |
| none | `UseOutboxDispatchSettings` | 0.084 | 0.038 | 0.032 | 0.013 | 0.048 | 0.201 |
| 0.5 ms | plain | 0.764 | 0.662 | 0.051 | 0.051 | 0.663 | 0.937 |
| 0.5 ms | `UseOutboxDispatchSettings` | 0.724 | 0.680 | 0.052 | about 0 | 0.690 | 0.844 |

- With the dispatch settings a read is 0.084 ms: 0.038 ms of round trip, 0.032 ms of claim on the server and 0.013 ms in
  the client. The 2.7 ms measured on Windows with Docker Desktop was the host's round trip, not library time.
- With a network, the read is the round trip (0.68 of 0.72 ms).
- A data source without `UseOutboxDispatchSettings` costs 0.1 ms more per read on localhost.
- A batch that is disposed without a save pays a second round trip for its rollback.

**Verdict: nothing in the library to remove.** The comparison's read lane agrees: `Princz` reads one 512 B message in
0.305 ms against Wolverine's 0.365 ms on this host (ranges overlap), so the plan's "behind Wolverine" at batch 1 does not
reproduce here.

## E1: a duplicate returns before its rollback

Inbox lane, milliseconds per operation. `Wolverine-store` is unchanged code, so it is the control for the lane.

| Database delay | Row | Build | Duplicate | First delivery | First delivery B/op |
|---|---|---|---|---|---|
| none (10 rounds) | Princz-repository | base | 0.391 [0.293-0.428] | 0.659 [0.539-0.725] | 2,566 [2,526-2,591] |
| none | Princz-repository | PR | 0.420 [0.326-0.469] | 0.820 [0.696-0.938] | 2,890 [2,826-2,912] |
| none | Wolverine-store | base | 0.699 [0.552-0.920] | 1.713 [1.362-2.229] | 14,160 |
| none | Wolverine-store | PR | 0.936 [0.757-1.270] | 2.096 [1.736-2.475] | 14,142 |
| 0.5 ms (6 rounds) | Princz-repository | base | 1.770 [1.591-1.962] | 2.054 [1.942-2.196] | 2,557 [2,556-2,562] |
| 0.5 ms | Princz-repository | PR | 1.101 [0.885-1.482] | 1.900 [1.792-2.545] | 2,892 [2,890-2,910] |
| 0.5 ms | Wolverine-store | base | 1.299 [1.185-1.446] | 2.943 [2.575-3.286] | 14,052 |
| 0.5 ms | Wolverine-store | PR | 1.398 [1.334-1.511] | 3.128 [2.878-3.306] | 13,935 |

- **Localhost: no gain.** A round trip costs 0.04 ms, so there is nothing to save. The storage rows of this lane ran 1.2
  to 1.3x slower in the PR build, the unchanged Wolverine and Erickson rows included, so its localhost timings say
  nothing about E1.
- **With a network: the duplicate is 38% faster**, 1.77 to 1.10 ms, ranges apart, 6 of 6 rounds. That is one round trip
  out of the caller's wait, as designed. `Princz-consumer-inmemory` shows the same (1.99 to 1.38 ms). First delivery is
  unchanged (ranges overlap).
- Against Wolverine in the same process, with the delay: 1.10 ms against 1.40 ms, Princz faster in 6 of 6 rounds; the
  ranges touch (0.885-1.482 against 1.334-1.511).
- **The 326 B on first delivery** is the lane's bookkeeping, not a cost of a first delivery. The lane measures a first
  delivery right after the previous duplicate, and the counter is process wide, so the duplicate's background rollback is
  counted in the next operation. Per pair of operations the PR allocates about 350 B more, which is the task that ends
  the duplicate. This reading follows from the lane's code; no separate run isolated it.

**Verdict: keep if the inbox lane is published; otherwise it does not matter.** Every real deployment has a network
between the consumer and the database, and there the gate holds. The price is about 350 B per duplicate and a rollback
nobody awaits; `InboxDuplicateRollbackTests` covers the pool of four and the failed rollback.

## A2: fillfactor on the churn table

E12, arms `L1-U` (fillfactor 100), `L1-UF70`, `L1-UF60` and `L1-UF` (50), single table with MarkProcessed, 2,000
messages per second, PR build `a65bb8d`. `pg_walinspect` was present, so every run has its record breakdown. Every run
passed the ledger: nothing lost, no unexplained duplicate.

### The design's setting: `checkpoint_timeout=30s`, 60 s window, 3 reps

| Payload | Arm | WAL B/msg | against `L1-U` | Heap at end, MB | Claim p99 ms |
|---|---|---|---:|---:|---:|
| 256 B | `L1-U` | 1,094 [1,084-1,127] | | 75 | 1.58 |
| 256 B | `L1-UF70` | 1,086 [1,074-1,099] | -1% | 89 | 1.55 |
| 256 B | `L1-UF60` | 1,077 [1,075-1,100] | -2% | 106 | 1.38 |
| 256 B | `L1-UF` | 1,095 [1,054-1,098] | 0% | 127 | 1.42 |
| 1 KiB | `L1-U` | 2,651 [2,383-2,684] | | 257 | 1.71 |
| 1 KiB | `L1-UF70` | 2,542 [2,528-2,652] | -4% | 303 | 2.04 |
| 1 KiB | `L1-UF60` | 2,647 [2,643-2,664] | 0% | 374 | 2.18 |
| 1 KiB | `L1-UF` | 2,480 [2,472-2,577] | -6% | 496 | 2.01 |
| M | `L1-U` | 2,213 [2,196-2,261] | | 145 | 2.72 |
| M | `L1-UF70` | 2,198 [2,179-2,209] | -1% | 200 | 2.97 |
| M | `L1-UF60` | 2,149 [2,149-2,209] | -3% | 228 | 3.17 |
| M | `L1-UF` | 2,149 [2,104-2,176] | -3% | 270 | 3.25 |

Where the WAL goes at 1 KiB, bytes per message (medians):

| Arm | Heap UPDATE | Heap LOCK | Full-page images | Everything else | Total |
|---|---:|---:|---:|---:|---:|
| `L1-U` | 904 | 96 | 259 | 1,392 | 2,651 |
| `L1-UF70` | 402 | 70 | 664 | 1,406 | 2,542 |
| `L1-UF60` | 252 | 62 | 907 | 1,426 | 2,647 |
| `L1-UF` | 86 | 54 | 921 | 1,419 | 2,480 |

- **The update does stay on its page.** At fillfactor 50 the UPDATE record is 86 B instead of 904 B and there is exactly
  one LOCK record per update (1.77 at fillfactor 100). The plan's probe was right about the record. No update was HOT
  in any arm, as expected.
- **Vacuum's full-page images take the saving back.** Almost all image bytes belong to `Heap2/PRUNE_VACUUM_CLEANUP`.
  With 30-second checkpoints nearly every page vacuum cleans is changed for the first time since a checkpoint, so it is
  logged whole. At fillfactor 50 vacuum logs three times as many pages per message (0.36 against 0.12), and each still
  holds live rows, so each image is about twice as large. At fillfactor 100 the pages vacuum cleans hold only dead rows.
- **At 256 B there is nothing to save.** The update is already 130 B at fillfactor 100: the dispatcher completes a row
  within a millisecond, while its page is still being filled. The plan's 508 B per row came from one batch on a full,
  quiet table, which is a backlog and not this steady state.

### Longer checkpoint intervals, 1 KiB

| `checkpoint_timeout`, window | `L1-U` | `L1-UF70` | `L1-UF` (50) |
|---|---|---|---|
| 30 s, 60 s window, 3 reps | 2,651 | 2,542 (-4%) | 2,480 (-6%) |
| 5 min, 60 s window, 3 reps: no checkpoint inside a window | 2,400 [2,384-2,407] | | 1,562 [1,561-1,562] (-35%) |
| 5 min, 660 s window with retention purges, 1 rep | 2,780 | 2,238 (-19.5%) | 2,042 (-27%) |

- Without a checkpoint inside the window there are no full-page images in either arm, and fillfactor 50 writes 35% less.
  That row is the upper bound.
- The 660 s row is the nearest to a real deployment: one timed checkpoint inside the window and 1.2 million rows purged.
  Fillfactor 50 writes 27% less WAL with a heap 1.70x as large (748 against 440 MB); fillfactor 70 writes 19.5% less
  with a heap 1.23x as large (543 MB). It is one rep per arm, so a lead.
- Claim p99 in the 660 s runs was 1.99 ms (`L1-U`) and 3.30 ms (`L1-UF`). The fillfactor 70 run's 2.55 ms does not
  count: containers were being recreated on the host while it ran.
- Retention matters once the window is long enough to see it: `L1-U` writes 2,780 B per message over 660 s and 2,400 B
  in a 60 s window that purged nothing.

**Verdict: no fillfactor by default.** The gate to ship fails on every clause: at 256 B nothing can be saved, the heap
grows beyond 1.25x at fillfactor 50 and 60, and at the design's 30-second checkpoints the WAL saving is 6% at most. The
gate to close is met by the reason above, which is not the one the plan expected: the versions stay on their pages, and
vacuum's page images cost what the smaller update saved.

What the result is worth: with checkpoints 5 minutes or more apart, `OutboxSchema.ChurnFillFactorSql(layout, 70)` is a
real option for rows near 1 KiB when WAL volume matters more than table size. It stays opt-in.

**E12's 30-second pin is a worst case for any arm that touches pages late.** Articles on checkpoint tuning (EDB, Percona,
Adyen, Netdata) put production intervals at 15 to 60 minutes, and Percona measured 6x less WAL at 60 minutes than at 5.
The 2026-11-10 verdicts (Split against SingleTable, the removed `DeleteState` mode, `L1-T`) were taken at 30 seconds
without a record breakdown, so their full-page share is unknown. `wal_records.csv` now has it for every run.

## Tests

The suite ran on `a65bb8d` and had two failures, neither a timing regression:

- `RabbitMqBatchPublishTests.MessageThatClosesTheChannel...` failed in 3 of 5 runs. The queue held one message more than
  the publisher reported as published: a message marked interrupted had been delivered. At-least-once allows that
  duplicate, so the assertion was too strict. The branch fixed it in `6e237ce` by asserting a range.
- `OutboxLayoutCrossTests` failed once with `OUTBOX_TEST_LAYOUT=Split` while a build ran beside it, and passed 3 of 3
  runs alone.

The suite was not run here on the branch's current head.

## Not measured

- **The fixed window.** Every lane number above is from `a65bb8d`. The ten rounds of `benchmarks/Outbox.Gates` on the
  fixed code (`6e237ce`) were stopped in round 2. Those two rounds showed, at 512 B x 100: process lane 688 B per batch
  against 1,168 B, and end to end at parallelism 64 the per-message row allocating 281 to 283 KB against the base's 283
  to 287 KB. So with a real broker the fixed window did not show the extra 10 KB per batch that the BenchmarkDotNet
  session reports for publishes that complete later. Two rounds are a lead, not a verdict.
- The E3 stall test (C1's duplicate clause) and the BenchmarkDotNet session of `Outbox.Gates`.
- C2 at a round trip of 1 ms and 2 ms.
- A2: payloads of 4 KiB and more, profile M and fillfactor 60 at long checkpoints, the Split layout's `S-UF`, and more
  than one rep of the 660 s runs. The CI experiments job runs the 30-second sweep with 5 reps.
- `wal_compression`, a shorter `autovacuum_naptime` and PostgreSQL 18, where data checksums are on by default and add
  full-page images for hint bits.
- A broker or a database on another machine, except for the delay added to PostgreSQL's replies.
- No lane has ten rounds on the database settings of `benchmarks/postgresql.conf`.

## The benchmark database from now on

`benchmarks/compose.yml` starts one PostgreSQL and one RabbitMQ with the container names and ports the harnesses expect.
`benchmarks/postgresql.conf` holds the settings, sized for this host (4 GB, 2 vCPUs, SSD):

| Setting | Value | Why |
|---|---|---|
| `shared_buffers`, `effective_cache_size` | 1GB, 2GB | The default 128 MB is smaller than E12's heap |
| `max_wal_size`, `min_wal_size` | 8GB, 1GB | No checkpoint forced by WAL volume in the middle of a lane |
| `checkpoint_timeout` | 30min by default; `PG_CHECKPOINT_TIMEOUT=30s` or `5min` for E12 | The one setting that differs between uses, so it is on the command line |
| `wal_keep_size` | 8GB | E12 reads a window's WAL after the window; 8 GB covers 11 minutes at 1 KiB |
| `random_page_cost`, `effective_io_concurrency` | 1.1, 200 | SSD |
| memory limit | 2,560 MB, no CPU limit | A guard without swap; a CPU quota throttles in bursts |

`benchmarks/postgres-init.sql` creates the diagnostic contrib extensions that cost nothing until called. Numbers taken
on this database are not comparable with the ones above.

For a production database the same reasoning gives, at 2,000 messages of 1 KiB per second (2.4 to 2.8 KB of WAL per
message): `checkpoint_timeout=30min` and `max_wal_size` of about 24 GB, twice the WAL of one interval. None of these
values was measured against an alternative.
