# Experiments 2026-11-08 (E1 to E8)

Status (2026-12-02): a dated record; the measurements below are unchanged. What changed since:

- Results folders (`results/`, cited throughout, and "not git-ignored" in E5) are git-ignored since `505160d`; the raw
  files are not in the repository.
- E1: the retry lane shipped, built on the `separate` arm. The arm's figures were recorded without host, repetitions or
  date.
- E3: `PublishParallelism` defaults to 16 (`OutboxOptions.cs:34`), not "done, uncommitted".
- E4: delete on complete is the default completion mode since `8477393`, not opt-in. At 8 KB the quiet-host run of
  2026-11-12 (KVM, 2 vCPU AMD EPYC 9645, Linux 6.12) measured the delete 1.5x slower than MarkProcessed (2.635 against
  1.765 ms, [experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md)), not 12% within noise.
- E5: the churn table's storage parameters shipped without E5 data.
- E7: the Npgsql notifier reconnects with backoff (`NpgsqlOutboxNotifier.cs`).
- E2: `PublishBatchTimeout` stayed at 30 s; the "summary below" it points to is the summary at the top.
- The Split layout shipped opt-in, and `toast_tuple_target = 128` (`L1-T`) was rejected in E12
  ([experiments-2026-11-10-e12.md](experiments-2026-11-10-e12.md)).

Eight experiments from `docs/reviews/2026-11-08-research-corpus-vs-code.md` section 3, run one after another on one workstation. Each harness lives in `benchmarks/Experiments/<name>/` and writes its raw data to `results/` there. This file summarises them. The numbers come from the per-experiment reports. Nothing here was re-measured.

No library code was changed. One harness had a compile fix: in E4, `Program.cs:230` used a deserializer method that does not exist. Nothing was committed.

## Environment (shared by all runs unless an experiment says otherwise)

| Item | Value |
|---|---|
| CPU | AMD Ryzen 9 9900X, 12 cores / 24 logical |
| RAM / OS | 48 to 50 GB, Windows 11 Pro 10.0.26200, High performance power plan |
| Runtime | .NET 10.0.10 (workstation concurrent GC), Npgsql 10.0.3, RabbitMQ.Client 7.0.0 |
| Code | `Princz.Outbox` 1.2.0-preview.1, git HEAD c7d4ab70 with 128 to 153 uncommitted files (dll SHA-256 413B1CBC...A209A24 in E3/E8) |
| Docker | Docker Desktop 29.5.3, WSL2 kernel 6.18.33; VM has 20 CPUs and 31 to 34 GB; **no CPU or memory limits on any container** |
| PostgreSQL | 17.11 (postgres:17-alpine), shared container `outbox-comparisons-pg` on 127.0.0.1:55432 (E5 used a fresh container per process) |
| PG settings | synchronous_commit=on, fsync=on, full_page_writes=on, wal_compression=off, shared_buffers 128 to 160 MB, max_wal_size=1GB, checkpoint_timeout=5min, autovacuum on |
| fsync speed | `pg_test_fsync`: fdatasync about 1,544 ops/s (648 us) (see `e2-broker-stall/results/pg_test_fsync.txt`) |
| RabbitMQ | 4.4.0 (rabbitmq:4-alpine): shared `outbox-comparisons-rabbit` on 127.0.0.1:55672, or a private Testcontainers broker (E2, E3) |
| Topology | client, PostgreSQL and RabbitMQ on one host; other idle containers running (a second Postgres, a Reactive Resume app) |

Method: fresh processes per arm, with arms interleaved (shuffled per rep with a fixed seed, or ABBA order). Results are given as min / median / max over processes. Every experiment was shortened to about 15 minutes of wall time. Each section says what was cut.

---

## E1: Retry index and waiting-row scan

**Question.** Does `ReadSql` with the current pending index scan every row that is waiting for a retry? Would a `coalesce(next_retry_at, created)` key fix that?

**Setup.** No broker. A 20k ready backlog, plus W rows waiting for retry with W = 0, 1k, 50k and 200k. 2 workers, a 20 s drain, 1% retry rate, and 200 due-retry probes. 3 processes per cell, 24 in total, shuffled with seed 20261108. The spec asked for 5 reps and a longer drain. Wall time was 11 min.

**Results** (median, with min to max shown only where it matters):

| W | Arm | Empty claim ms / buffers | Drain msg/s | Read p50 ms | Due probes unserved |
|---:|---|---|---|---|---|
| 0 | current | 0.046 / 0 | 24,339 (20.9k to 25.5k) | 1.56 | 0/200 |
| 0 | coalesce | 0.038 / 0 | 22,016 (15.3k to 26.0k) | 1.39 | **200/200** |
| 50k | current | 6.46 / 4,095 | 13,506 | 7.84 | 0/200 |
| 50k | coalesce | 0.043 / 3 | 23,125 | 1.36 | **200/200** |
| 200k | current | 27.7 / 16,373 | 3,309 (2.5k to 3.3k) | 51.9 | 0/200 (worst wait 3.5 to 5.4 s) |
| 200k | coalesce | 0.044 / 3 | 24,232 (24.1k to 26.4k) | 1.41 | **200/200** |
| 200k | coalesce + `clock_timestamp()` | 29.3 / 16,592 | n/a | n/a | n/a |

WAL per message is about 1.80 KB for current and about 1.86 KB for coalesce. HOT updates are close to 0% in both arms.

**Verdict.** The scan of waiting rows is real and grows linearly with W: at 200k waiting rows, throughput falls about 7x. The coalesce key fixes the scan, but only together with a stable time function (`statement_timestamp()` or a parameter). It also **starves due retries completely** while the backlog keeps refilling. **Fix the scan, but not with plain coalesce ordering.** Next, prototype a separate retry index claimed in its own pass (or alternated with the main claim), and re-run with `--reps 5 --seconds 40`.

Files: `benchmarks/Experiments/e1-retry-index/results/` (`summary.md`, `trials.csv`, `reads.csv`, `plans/`).

## E2: Broker stall and the open transaction

**Question.** While the broker is stalled, does the dispatcher's claim transaction stay open and hold back the vacuum horizon?

**Setup.** A private RabbitMQ that was paused for 10 s or 60 s, with ConcurrentBatches 1 or 4. Batch 100, parallelism 4, PublishBatchTimeout 30 s. Producers ran at about 200 xid/s, and VACUUM ran every 5 s as a stand-in for autovacuum. 3 processes per arm, 18 in total, seed 42. The 300 s stall was skipped, and the timeline was shortened. Wall time was 17 min.

**Results** (median [min to max]):

| Arm | age(xmin) | idle-in-tx s | dead_tup business | dead_tup outbox | dispatch tx max ms | recovery s | dup |
|---|---|---|---|---|---|---|---|
| cb1 baseline | 6 | 0 | 128 | 1,014 | 12 | n/a | 0 |
| cb1 stall 10 s | 1,995 | 9.94 | 1,957 | 2,727 | 9,997 | 1.82 | 0 |
| cb1 stall 60 s | 5,994 | 29.93 | 5,989 | 12,804 | 30,022 | 4.82 | 1 [1 to 2] |
| cb4 baseline | 6 | 0 | 153 | 816 | 10 | n/a | 0 |
| cb4 stall 10 s | 1,993 | 9.93 | 1,991 | 2,686 | 9,994 | 0.83 | 0 |
| cb4 stall 60 s | 5,995 | 29.95 | 5,990 | 12,877 | 30,014 | 1.82 | 1 |

Lock waiters stayed at 0 to 1, and business-read p99 stayed within 0.2 ms of baseline. No messages were lost.

**Verdict.** **Change needed.** The claim transaction stays idle in transaction until PublishBatchTimeout ends it, and that pins the xmin horizon **for the whole database**, so the user's business table bloats as well as the outbox. ConcurrentBatches does not help, because one stuck batch is enough to pin the horizon. The fix is to stop holding the transaction across publish: commit the claim before publishing. A smaller stopgap is to default PublishBatchTimeout to about 5 s and set `idle_in_transaction_session_timeout` on the dispatch connection.

Files: `benchmarks/Experiments/e2-broker-stall/results/`.

## E3: Publish parallelism

**Question.** What default should publish parallelism have?

**Setup.** A private RabbitMQ (classic durable queue; publishes persistent, mandatory and confirmed). Batch 100, ConcurrentBatches 1, **4 channels in every arm**. 20k messages of 512 B, plus one 10 s stall with PublishBatchTimeout 5 s. 5 processes per arm, shuffled. The spec's 60 s and 300 s stalls and its quorum-queue repeat were skipped. Wall time was 6 min.

**Results:**

| p | msg/s (min / median / max) | vs p4 | confirm p99 ms | confirm p99.9 ms range | stall duplicates (median) | recovery s |
|---|---|---|---|---|---|---|
| 4 | 5,268 / 5,436 / 5,581 | 1.00x | 0.85 | 1.10 to 1.34 | 8 | 1.46 |
| 16 | 10,510 / 10,897 / 11,330 | 2.00x | 1.21 | 1.55 to 7.30 | 16 | 0.25 |
| 32 | 13,192 / 13,324 / 13,757 | 2.45x | 1.67 | 6.44 to 15.8 | 32 | 0.12 |
| 64 | 14,511 / 15,369 / 15,851 | 2.83x | 2.43 | 8.87 to 16.9 | 64 | 0.12 |

The arms' ranges do not overlap. Stall retries charged are bimodal: usually 0, with occasional jumps to 4 to 16.

**Verdict.** **Change the default to 16.** It doubles throughput, and p99 rises only to about 1.2 ms. Above 32 the gains get small, the p99.9 tail grows about 10x, and stall duplicates grow in step with p. Re-measure with the channel count varied together with p, against a remote broker.

Files: `benchmarks/Experiments/e3-parallelism/results/`.

## E4: Delete on completion vs UPDATE plus cleanup

**Question.** Is deleting the row when dispatch completes better than marking it processed and deleting it later in cleanup?

**Setup.** Payloads of 512 B and 8 KiB (incompressible, so stored in TOAST). Fixed rate of 1000 msg/s, 10 s warm-up plus a 45 s window, then a 10k backlog drain. Cleanup every 10 s with retention 0, parallelism 32. 3 processes per arm per payload, in ABBA order. Both arms use a harness prototype store, so only the comparison between them is valid. The spec asked for 1 h, a 300 s cleanup interval with 7 days retention, and a 128 KiB payload. Wall time was 12 min.

**Results** (median, with ratio = delete / update):

| Metric | 512 B update | 512 B delete | ratio | 8 KiB update | 8 KiB delete | ratio |
|---|---|---|---|---|---|---|
| WAL B/msg (sustained) | 1,714 | 1,116 | 0.65 | 10,945 | 10,493 | 0.96 |
| WAL B/msg (drain) | 1,981 | 1,054 | 0.53 | 10,518 | 10,521 | 1.00 |
| Drain msg/s | 12,509 | 15,172 | 1.21 | 5,409 | 4,738 | **0.88** |
| p99 ms | 10.4 | 9.6 | 0.92 | 733 (11.5 to 2,639) | 31.7 | 0.04 |
| n_dead_tup max | 48,109 | 25,061 | 0.52 | 61,490 | 34,208 | 0.56 |
| Cleanup total ms | 225 | 28 | 0.12 | 1,356 | 27 | 0.02 |

At 8 KiB, the UPDATE arm's cleanup cycles took 224 to 841 ms. In 2 of its 3 runs the producer stalled, by up to 2.8 s.

**Verdict.** **Make it opt-in when ProcessedRetention = 0.** At 512 B the arm's ranges do not overlap: 35 to 47% less WAL, half the dead tuples and much cheaper cleanup. At 8 KiB it removes the cleanup stalls. Do not make it the default yet: the 8 KiB drain is about 12% slower (the ranges partly overlap), and 128 KiB and compressible payloads have not been run.

Files: `benchmarks/Experiments/e4-delete-on-complete/results/`.

## E5: Autovacuum tuning (scale_factor = 0 plus threshold)

**Question.** Does setting `autovacuum_vacuum_scale_factor=0, autovacuum_vacuum_threshold=10000` on the outbox table keep read latency and the pending index flat under sustained churn?

**Setup (planned).** A fresh Postgres container per process, 600k seed rows, 500 msg/s for 100 s, cleanup every 20 s, naptime 15 s, and 3 processes per arm.

**Results.** **The full run produced no data.** The `20261108-204755` folder has only `environment.json` and an empty `runs/` folder, and no summary was written. The only finished run is the smoke run `20261108-204649`: 1 process per arm, 20 s, and 50k seed rows. **Autovacuum did not fire in either arm**, which the harness's own validity check flags. In the smoke run, read p99 was 1.78 ms (default) against 1.70 ms (tuned), and dead tuples were 1.47% against 1.46%. The two arms are the same, which is expected, since neither arm vacuumed.

**Verdict.** **Inconclusive, so no change.** Re-run the full configuration, and check that autovacuum fires at least once in the tuned arm before reading any result.

Files: `benchmarks/Experiments/e5-autovacuum/results/20261108-204649/` (smoke run) and `.../20261108-204755/` (incomplete).

## E6: Open-loop latency

**Question.** What end-to-end latency do messages see at a fixed arrival rate, without the coordinated omission that closed-loop measurement hides?

**Setup.** The real `OutboxBackgroundService` with the array writer: batch 100, 32 in flight, 4 concurrent batches, 4 channels. A closed-loop capacity probe gave a median of 5,820 msg/s. Evenly spaced arrivals at 50%, 90% and 110% of that rate. 5 s warm-up plus 30 s per arm, 3 processes per arm, 15 in total. Wall time was 8 min.

**Results** (ms, min / median / max):

| Arm | offered msg/s | p50 | p99 | p99.9 | max |
|---|---|---|---|---|---|
| open-50 | 2,910 | 5.03 / 5.59 / 25.0 | 8.0 / 99.9 / 264 | 18.0 / 141 / 405 | 33 / 153 / 423 |
| open-90 | 5,238 | 6.47 / 21.2 / 21.6 | 10.8 / 591 / 1,353 | 26.5 / 611 / 1,389 | 38 / 620 / 1,400 |
| open-110 | 6,402 | 9.28 / 9.99 / 10.26 | 18.2 / 25.7 / 1,942 | 24.3 / 34.2 / 1,985 | 31 / 40 / 1,995 |
| closed-group | 12,523 | 11.1 / 12.4 / 12.5 | 30.9 / 32.9 / 52.3 | 44.4 / 44.6 / 147 | 60 / 78 / 1,539 |

**Verdict.** **Measure more; no change.** The tail is **bimodal**. Four of the nine open-loop runs had an episode of 0.25 to 2 s, and the episodes did not track the offered load. Outside those episodes, p99 was 8 to 26 ms even at 6.4k msg/s. In open-90, commit p99 (301 ms) was about the same as dispatch p99 (307 ms). That points to Postgres WAL or checkpoint I/O inside the Docker VM, but this was not tested. The capacity probe never reached steady state, so the 50/90/110 labels are only nominal. Re-run with a rate sweep, 120 s arms, `log_checkpoints`, and sampling of `pg_stat_wal`.

Files: `benchmarks/Experiments/e6-open-loop-latency/results/20261108-204819/` (124 MB of raw CSV, not git-ignored).

## E7: LISTEN/NOTIFY vs 5 s polling

**Question.** When the producer runs in a different process from the dispatcher, how much latency does a NOTIFY wake-up save, and what does it cost?

**Setup.** A trigger that sends NOTIFY on INSERT, against a 5 s poll. A trickle of about 1 msg/s (gaps uniform from 750 to 1250 ms) for 60 s, plus a 30 s idle window. 3 fresh process pairs per arm, interleaved. Wall time was 10 min.

**Results:**

| Arm | e2e p50 ms | e2e p99 ms (pooled, n=180) | idle CPU ms/s | trickle CPU ms/s |
|---|---|---|---|---|
| notify | 4.5 | 7.1 | 0.0 to 1.0 | 13.5 / 14.2 / 15.4 |
| poll | 2,545 | 4,939 | 1.0 to 1.6 | 8.2 / 8.7 / 10.2 |

There were no missing or duplicate messages. Poll latency is spread evenly from 0 to 5 s, and notify latency forms a single tight peak.

**Verdict.** **Make it opt-in, and keep polling as the safety net.** It moves p50 from 2.5 s (half the 5 s poll) to 4.5 ms. The extra cost is about 6 ms/s of CPU while messages are flowing, and idle CPU shows no measurable difference. Before shipping, add LISTEN reconnect (with a wake-up signal after reconnecting) and measure the cost of NOTIFY under high write throughput. The trigger currently fires once per INSERT statement.

Files: `benchmarks/Experiments/e7-listen-notify/results/`.

## E8: Allocations when dispatching large payloads

**Question.** Does dispatch allocate about 2x the payload per message at 128 KiB?

**Setup.** 128 KiB payloads, batch 100, waves of 2000 rows, 2 warm-up waves plus 5 measured and 2 traced, parallelism 4, 4 channels. 5 processes per arm, shuffled with seed 8. Nothing was shortened. Wall time was 3.6 min.

**Results** (bytes allocated per message, one value per process):

| Arm | min | median | max | median / payload |
|---|---|---|---|---|
| read prototype (slab kept for the process) | 695 | 729 | 924 | 0.006 |
| read (library store) | 603 | 671 | 3,057 | 0.005 |
| dispatch, no-op publisher | 630 | 1,733 | 2,466 | 0.013 |
| dispatch, RabbitMQ | 1,056 | 2,721 | 4,438 | 0.021 |

No gen0, gen1 or gen2 collections happened in any measured window. Occasionally, a wave allocated a fresh 5 to 24 MiB array: 6 of 25 waves in dispatch-rabbit, and none in the prototype arm. This looks like an `ArrayPool.Shared` miss on the largest slab size, but that cause is inferred, not traced.

**Verdict.** **No change.** Dispatch allocates about 0.02x the payload, not 2x. The 2x seen earlier belongs to the receiver and decode side (about 262 KB per decode in the codec evaluation). Keeping or presizing the batch slab could remove the rare 16 MiB miss, but the data does not justify it yet.

Files: `benchmarks/Experiments/e8-large-payload-alloc/results/e8-20261108-211134*`.

---

## Summary

| Experiment | Verdict | Library change |
|---|---|---|
| E1 retry index | Scan of waiting rows confirmed (about 7x throughput loss at 200k waiting rows); coalesce key fixes it but starves due retries; two-stream smoke looks good, confirmatory run did not complete | Not yet. Re-run the two-stream arm with 5 reps including 200k |
| E2 broker stall | The claim transaction stays open for up to PublishBatchTimeout and pins the vacuum horizon for the whole database | **Bounded, not urgent.** The 300 s rerun (2026-11-09) shows PublishBatchTimeout caps the pin at one timeout (about 6,000 xids) and dead tuples stay bounded. Commit-before-publish (E11 lease claim) stays the structural fix |
| E3 parallelism | p16 doubles throughput over p4, confirm p99 0.85 -> 1.21 ms on localhost; above 32 the gains get small and the tail grows | **Yes, done** (uncommitted). Default parallelism 16 |
| E4 delete on complete | 512 B: 35 to 47% less WAL and no cleanup cost; 8 KiB: removes cleanup stalls; the drain looked 12% slower, within noise (3 runs, 45 s) | **Opt-in** when ProcessedRetention = 0; not the default |
| E5 autovacuum | Full run did not complete; autovacuum never fired in the smoke run | None. Re-run |
| E6 open-loop latency | Bimodal tail of 0.25 to 2 s, likely WAL or checkpoint I/O (not tested) | None. Measure more |
| E7 LISTEN/NOTIFY | p50 2.5 s to 4.5 ms for about 6 ms/s of CPU while messages flow | **Opt-in**, after adding reconnect |
| E8 large-payload alloc | Dispatch allocates about 0.02x the payload, not 2x; no GCs | None |
| E10 pooled vs lanes (2026-11-09) | End to end on localhost, Lanes is no faster (read p50 ranges overlap, drain msg/s equal). With ConcurrentBatches 4 it first recovered 3x slower after a fault; after the lane store learned to drop every idle lane when one breaks, it recovers like Pooled (re-run) | **Keep Pooled as the default**; Lanes stays opt-in, now with no recovery penalty |

## Caveats

- **Samples are small.** Runs used 3 processes per arm (5 in E3 and E8, 1 in the E5 smoke run), so the min to max ranges show spread, not a distribution. Only effects with non-overlapping ranges are claimed: E1 at 50k and above, E2's horizon numbers, E3 throughput, E4's 512 B WAL and cleanup, and E7.
- **Everything was shortened** to about 15 minutes per experiment. E4 ran 45 s instead of 1 h, and E5 was meant to run 100 s instead of 1 to 2 h. Steady-state effects such as bloat, autovacuum cycles and checkpoints are under-sampled, or missing entirely as in E5.
- **One noisy host.** Docker Desktop on WSL2 with no container limits, the database and broker on localhost, and unrelated containers running. Windows timer granularity puts a floor of about 23 ms under commit p99 (E2) and about 15.6 ms on CPU-time readings (E7). A real network round-trip would favour higher parallelism (E3) and would change absolute latencies everywhere.
- **Shared database.** Most experiments reused the `outbox_compare` database, truncated between runs, so earlier bloat and the state of the WAL and checkpoints carry over. Only E5 used fresh containers.
- **The code under test was a dirty tree** (about 150 uncommitted files on top of c7d4ab70). The numbers belong to that tree, not to any tagged release.
- **Prototypes, not library code:** E1's alternative index, E4's delete store and E7's trigger exist only in the harnesses. E4's absolute msg/s is below the real library store.
- **Harness defects:** E2 under-counts received messages in its first two runs, because the queue is deleted before the consumer catches up; no headline metric depends on this. E6's `environment.json` does not record Docker limits, because it inspects containers with the wrong name. E6's capacity probe never reached steady state.

---

## E1 confirmatory (2026-11-09)

**Question.** Does a two-stream claim (fresh rows and due retries claimed in one statement from two partial indexes) keep the claim flat as waiting rows grow, without starving either stream?

**Status.** **No confirmatory data.** The planned run (`--reps 5 --seconds 40`, W up to 200k) did not complete. At 08:27 no E1 process was running, `results/reads.csv` held only its header, there was no new `trials.csv` or `summary.md`, and the run log was empty. The old `trials.csv` from 11-08 is deleted in the working tree; recover it from git if needed. The library is unchanged.

**Smoke run only** (1 process per arm, so no spread; 6 s drain; W = 0 and 50k, 200k not run):

| Measure | W = 0 | W = 50k | Current claim at 50k |
|---|---|---|---|
| Claim with backlog (EXPLAIN) | 0.160 ms | 0.184 ms | 4.17 ms |
| Claim on empty table | 0.108 ms | 0.115 ms | 4.72 ms |
| Read p50 during drain | 0.82 ms | 1.00 ms | 5.27 ms |
| Retry probes unserved | 0/200 | 0/200 | n/a |
| Retry storm: fresh probes unserved | 0/200 | 0/200 | n/a |
| Retry storm: fresh wait p50 | 24 ms | 38 ms | n/a |
| Retry storm: due retries served | 20,000/20,000 | 20,000/20,000 | n/a |

**Verdict.** Promising, not claimable: one process per arm cannot meet the bar. Open points for the full run: at 50k the two-stream drain was 20,472 msg/s against 29,283 for the coalesce key (noise or real cost); its claim at W = 0 is about 0.16 ms against 0.06 ms for the current one; and it must hold at 200k. Adopt (replace `ReadSql`, add the partial-index migration and three tests) only if the full run shows a flat claim, no unserved retry probes and no fresh starvation.

Files: smoke summary in the session scratchpad (`e1smoke/summary.md`), not in the repo.

## E2 300 s (2026-11-09)

**Question.** With a 300 s stall, do dead tuples stay bounded once `PublishBatchTimeout` (30 s) ends the first stuck transaction, or does the horizon stay pinned?

**Setup.** `-- --reps 5 --stalls 300 --post 45 --output benchmarks/Experiments/e2-broker-stall/results/stall300` on a fresh database (`outbox_e2_v2`, squashed schema). Arms: ConcurrentBatches 1 or 4, with and without a 300 s `docker pause` of a private RabbitMQ. 5 processes per arm, 20 in total, arm order shuffled (seed 42), 65 min. Built from `c71dfec` plus uncommitted harness edits. An earlier launch at 08:35 produced no data and was discarded.

| arm | xmin age max | idle in tx max s | dead business early -> late | dead outbox early -> late | commit p99 stall ms (limit) | recovery s | duplicates |
|---|---|---|---|---|---|---|---|
| cb1 stall 300 s | 5,995 [5,993-5,997] | 29.95 | 5,991 -> 696 [600-879] | 21 -> 0 | 23.79 [23.76-55.49] (69.8) | 22.84 [21.83-23.83] | 21 [21-22] |
| cb4 stall 300 s | 5,994 [5,991-5,997] | 29.95 | 5,990 -> 763 [398-823] | 16 -> 0 | 54.81 [23.77-56.61] (106) | 6.84 [6.83-7.83] | 21 [21-23] |

Baselines: xmin age max 5 to 6, no idle-in-transaction time, commit p99 23 to 35 ms. Every arm passed every budget line in 5 of 5 runs (horizon <= 7,500 xids, dead tuples bounded, producer p99 <= 3x baseline). No producer failures, nothing shed, no retries charged; 8 outages logged per stalled run.

Commit p99 values here are bounded below by the ~15.6 ms `Task.Delay(1)` pacer on Windows, so they are not comparable absolutes.

**Reading.** The horizon is pinned for at most one `PublishBatchTimeout` at a time, never for the whole stall. Each stuck claim transaction rolls back after 30 s, and the next one stays open for 30 s again, so the xmin age saw-tooths up to about 6,000 xids (30 s x 200 xid/s) and VACUUM keeps up between the teeth. Late-stall dead tuples are about an eighth of the early peak. Each timeout republishes its in-flight batch, which gives the 21 duplicates per run. ConcurrentBatches 4 recovers about 3x faster (6.8 s vs 22.8 s) at the cost of roughly double the producer commit p99 during the stall (still within budget).

**Verdict.** **No stopgap needed for the vacuum horizon at default settings.** `PublishBatchTimeout` already bounds the damage to one timeout's worth of xids, and a lower timeout shrinks it in proportion. Committing the claim before publishing (a lease claim, E11) is still the structural fix: it removes the 30 s idle-in-transaction window and the duplicates' cause, but it is no longer urgent. This supersedes the stopgap line for E2 in the summary below. Files: `benchmarks/Experiments/e2-broker-stall/results/stall300/` (`results.md`, `runs.csv`, `timeseries.csv`).

## E9: INCLUDE payload, split payload/state, stored payload sizes (2026-11-09)

**Question.** (A) Does a covering index (`INCLUDE (content)` or only the small columns) make the claim faster? (B) Does moving the payload to its own table, so completions update only a narrow state row, cut WAL and bloat? (C) How large is a payload once PostgreSQL stores it?

**Setup.** `dotnet run -c Release --project benchmarks/Experiments/e9-include-split-size`, 12 min 52 s, PostgreSQL 17.11, commit `1189479` plus a dirty tree, 2 repetitions per cell, one process per arm, size and repetition, interleaved. Full tables: `benchmarks/Experiments/e9-include-split-size/results/summary.md`.

**Part A: INCLUDE.**
- Every locking claim (`FOR UPDATE SKIP LOCKED`, the library's `ReadSql`) is a plain Index Scan in every arm; the Index Only Scan appears only for the lockless `simple` shape. With a stale visibility map, even that scan fetched every heap row (2,000 heap fetches after 2,000 completions).
- `INCLUDE (content)` makes the index 5.4x larger at 150 B, 31x at 1 KiB of random bytes, and 93x for TOASTed payloads, because the index holds the compressed value inline. Random payloads of 4 KiB or more cannot be inserted at all (`index row size 4144 exceeds btree version 4 maximum 2704`). Drain read p99 rose to 3-54 ms against 1.1-7.4 ms for `current`, WAL per message rose 20-100 %, and drain throughput fell everywhere except one noisy 150 B JSON cell.
- `include-small` (non-payload columns only) matched `current` within noise. It is pointless while the claim locks rows.

**Part B: split.** `single` is one table. `split` is `outbox_payloads(id, content)` plus a narrow state table, with both INSERTs in one transaction.

| Size (stored) | WAL B/complete single → split | WAL B/insert single → split | Drain read p50 ms | Dead tuple KiB after 6 s E2E | E2E completed msg/s |
|---|---|---|---|---|---|
| 150 B (154 inline) | 780 → 429 | 596 → 786 | 0.66 → 0.99 | 650 → 89 | 976 → 1,874 (single noisy: 680-1,272) |
| 1 KiB (1,028 inline) | 2,537 → 426 | 1,455 → 1,661 | 0.85 → 1.17 | 3,268 → 80 | 1,918 → 1,854 |
| 4 KiB JSON (1,324 pglz inline) | 3,130 → 428 | 1,753 → 1,958 | 1.52 → 1.80 | 3,134 → 69 | 1,428 → 1,757 (single noisy) |
| 16 KiB JSON (4,212 TOASTed) | 506 → 426 | 5,072 → 5,284 | 6.77 → 7.20 | 112 → 52 | 903 → 1,134 (both noisy) |

- WAL and size cells are deterministic (min ≈ max). Throughput cells come from 2 repetitions with wide spreads, so they are not claimable.
- The split's gain is exactly the predicted one: a completion no longer rewrites an inline payload, so completion WAL drops to about 427 B at every size, and dead-tuple volume falls 7-40x for inline payloads. Once the payload is TOASTed, there is little left to gain.
- Costs: about 200 B more WAL per insert, and a claim twice as expensive (403 buffers, 0.13 ms against about 190 buffers, 0.075 ms; read p50 +0.3 ms) because it walks the state index and then the payload primary key.
- End to end (inserts plus completions, insert-bound), WAL per operation is a wash: 450 → 542 at 150 B, 914 → 979 at 1 KiB, 1,312 → 1,129 at 4 KiB.

**Part C: stored sizes.** Payloads under about 1,968 B of content are stored as written. Above that, pglz compresses JSON to about 40 % (2,756 B → 1,296 B) and still keeps it inline; random bytes go out of line uncompressed. Sample events:
- small: 491-786 B, stored as is;
- medium: 2.0-2.8 KB, stored as 962-1,296 B;
- large: 10.9-14.3 KB, TOASTed to 3.6-4.4 KB.

MessagePack+LZ4 payloads are stored larger than plain MessagePack after pglz (1,341 B against 1,260 B, and 5,499 B against 4,364 B), which supports the plain default.

**Verdict.**
- **INCLUDE: rejected**, for both variants. The row lock rules out the index-only scan, and the covering index only adds size, WAL and tail latency.
- **Split: not adopted for now.** It wins only for WAL on completion and for dead tuples, for payloads stored inline. Delete-on-complete (E4) already removes the payload rewrite on completion without a schema change. With delete-on-complete, only retries would still copy the payload, and retries are rare once they have their own lane.
- Revisit the split only if inline-payload bloat shows up with delete-on-complete enabled. The cheaper next step is a one-table arm with `ALTER TABLE ... SET (toast_tuple_target = 128)`, which compresses or moves small payloads out of line.

## E10: Pooled vs lane dispatch connections, end to end (2026-11-09)

**Question.** Should the default `OutboxDispatchConnections` change from Pooled to Lanes? The decision rule was fixed in the harness before the run: switch only if the warm drain is not slower, read p50 is lower with non-overlapping ranges, and after each fault Lanes loses nothing, charges no more retries and recovers within 2x Pooled.

**Setup.** `dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes -- --reps 5`, 25 min. Arms Pooled and Lanes, each with ConcurrentBatches 1 and 4; batch 100, library defaults otherwise (parallelism 16). Dispatch on its own data source with `UseOutboxDispatchSettings(cb, mode)`, the real store wrapped in a timing decorator, real RabbitMQ with confirms (Testcontainers), a consumer matching every received id against the ids the run sent. Phases per process: P1 warm drain of 20,000 x 512 B, P2 open-loop trickle at 100 msg/s for 20 s, P3 45 s idle then a 1,000-message burst, P4 `pg_terminate_backend` of every dispatch session then a burst, P5 `docker restart` of PostgreSQL then a burst. 5 fresh processes per arm, shuffled (seed 42). Built from `4d5934b` plus the uncommitted harness.

| arm | P1 msg/s | P1 read p50 ms | P2 e2e p99 ms | P4 recovery s | P4 store exceptions | P5 recovery s | P5 store exceptions |
|---|---|---|---|---|---|---|---|
| pooled cb1 | 12,103 [10,406-13,344] | 0.76 [0.74-0.79] | 20.38 [19.97-36.75] | 2.09 [2.09-2.10] | 1 | 0.08 [0.08-0.08] | 1 |
| lanes cb1 | 13,061 [12,244-13,969] | 0.76 [0.72-0.81] | 20.33 [20.14-20.44] | 2.10 [2.08-2.12] | 2 | 0.08 [0.07-0.08] | 1 |
| pooled cb4 | 40,196 [38,067-42,312] | 1.04 [0.99-1.07] | 20.17 [20.06-20.43] | 2.05 [2.04-2.06] | 1 | 0.67 [0.04-0.67] | 1-3 |
| lanes cb4 | 40,609 [36,859-41,379] | 0.98 [0.97-1.04] | 20.38 [20.17-20.50] | 6.07 [6.06-6.08] | 4 | 5.62 [5.55-5.65] | 4-5 |

In every run of every arm: nothing lost, no foreign or duplicate deliveries, no retries charged, nothing left pending. P2 e2e p99 is bounded below by the ~15.6 ms `Task.Delay(1)` pacer on Windows, so it is not a comparable absolute. P2 e2e latency includes the ~10 ms scheduling floor of the open-loop producer on Windows; commit-to-receive p50 was about 1 ms in every arm. P3 (idle 45 s, then a burst) showed no cold-start penalty in either mode: first read about 1 ms, recovery 0.03 to 0.07 s.

**Reading.** On localhost the lane store's prepared-statement and no-reset savings do not show end to end: the read p50 ranges overlap at both ConcurrentBatches values and drain throughput is the same. After a fault, each held lane is a dead connection that fails one dispatch tick before it is dropped, and each failed tick costs the error delay (about 2 s). With ConcurrentBatches 4 that is 4 failed ticks and about 6 s to recover, against one failed tick and 2 s for Pooled, whose pool discards all its broken idle connections at once. With ConcurrentBatches 1 the two modes recover alike.

**Verdict.** **Keep Pooled as the default; Lanes stays opt-in.** Clause 1b is "insufficient" (no read advantage) and clause 2c fails for ConcurrentBatches 4 in both fault phases. If Lanes is to become attractive, it first needs to drop every idle lane when one lane fails with a broken connection, so recovery costs one tick like Pooled; and a test against a remote server, where a round trip saved per batch is worth more than on localhost. Files: `benchmarks/Experiments/e10-pooled-vs-lanes/results/` (`results.md`, `runs.csv`, `timeseries.csv`, `statements.csv`, `relations.csv`).


**Re-run after the recovery fix (2026-11-09).** `NpgsqlLaneOutboxStore` now treats a lane that comes back with a broken connection as a sign that the server went away: it clears the data source's pool, so the dead sockets of dropped lanes are not handed out again, and drops every idle lane, so the next batches open fresh connections instead of each failing on another dead lane. The new contract test `BrokenLane_DropsEveryIdleLane_SoOnlyOneBatchFails` fails without the change and passes with it. Same command and settings, `--output results/drop-idle`, 25 min.

| arm | P1 msg/s | P1 read p50 ms | P2 e2e p99 ms | P4 recovery s | P4 store exceptions | P5 recovery s | P5 store exceptions |
|---|---|---|---|---|---|---|---|
| pooled cb1 | 12,167 [11,696-12,762] | 0.82 [0.80-0.87] | 20.63 [20.23-21.12] | 2.11 [2.08-2.13] | 1 | 0.08 [0.08-0.08] | 1 |
| lanes cb1 | 12,653 [12,033-13,144] | 0.78 [0.75-0.81] | 20.39 [20.13-20.48] | 2.09 [2.08-2.11] | 1 | 0.08 [0.08-0.10] | 1 |
| pooled cb4 | 38,505 [30,486-39,415] | 1.06 [0.98-1.16] | 20.50 [20.21-20.93] | 2.05 [2.05-2.05] | 1 | 0.05 [0.04-0.05] | 1 |
| lanes cb4 | 37,648 [34,870-38,975] | 1.09 [1.05-1.11] | 20.40 [20.25-20.75] | **2.05 [2.05-2.06]** | **1** | **0.06 [0.05-0.71]** | 1 [1-3] |

Lanes cb4 recovery went from 6.07 s to 2.05 s after a backend kill and from 5.62 s to 0.06 s after a restart, with one failed batch instead of four. Lanes cb1 also drops from two exceptions to one after a backend kill. Again nothing lost, duplicated, retried or left pending. Every recovery clause now passes for both ConcurrentBatches values; the verdict stays "keep Pooled" only because clause 1b is still insufficient: the read p50 ranges overlap. Two Docker image builds for the diagnostics image overlapped the first repetitions of this run, so the low ends of the cb4 msg/s ranges (30,486 and 34,870) are probably host noise; the medians match the first run within 5%. What would still change the default is a measured read advantage, which needs a run against a remote server.

The lease-claim experiment (claim in a short transaction instead of holding it during publish), previously called E10 in the tooling review, is now E11.

**Latency sweep (2026-11-22, owner decision K1).** The question left open above: does Lanes read faster once a round trip costs more than on localhost? `--reps 5 --delays 0,0.5,1,2,5 --pg-container outbox-e10-pg`, 2 h 9 min, on the Windows workstation (Docker Desktop, PostgreSQL 17.11-alpine with `benchmarks/postgresql.conf`, 2,560 MB, `checkpoint_timeout=30min`), built from `8e043cd` plus the uncommitted round-2 tree. Each delay is a constant `tc netem` delay on the PostgreSQL container's replies, verified per child with 200 `SELECT 1` round trips. Same phases, arms and rule as above. Cells: median [min-max] of 5 runs.

| one-way delay ms | SELECT 1 p50 ms | cb | pooled msg/s | lanes msg/s | pooled read p50 ms | lanes read p50 ms | lanes/pooled read p50 per rep |
|---|---|---|---|---|---|---|---|
| 0 | 0.29 | 1 | 13,144 [13,032-14,057] | 13,681 [11,051-14,012] | 0.82 [0.75-0.85] | 0.82 [0.78-0.85] | 0.97, 1.02, 0.96, 1.14, 0.97 |
| 0 | 0.29 | 4 | 40,310 [38,845-42,524] | 38,157 [33,714-39,810] | 1.11 [1.08-1.17] | 1.15 [1.12-1.26] | 0.96, 1.04, 1.06, 1.17, 1.03 |
| 0.5 | 1.35 | 1 | 10,530 [10,162-10,801] | 10,800 [10,505-10,890] | 1.81 [1.79-1.84] | 1.80 [1.75-1.83] | 1.02, 0.99, 0.97, 0.98, 0.98 |
| 0.5 | 1.36 | 4 | 33,648 [21,954-36,356] | 33,369 [33,296-35,349] | 2.10 [2.04-2.12] | 2.05 [2.03-2.07] | 0.97, 1.00, 0.96, 0.97, 1.01 |
| 1 | 2.44 | 1 | 8,464 [7,915-8,747] | 8,480 [8,153-8,562] | 2.88 [2.82-2.99] | 2.86 [2.83-2.88] | 0.98, 0.99, 0.96, 0.98, 1.02 |
| 1 | 2.44 | 4 | 29,995 [28,963-30,985] | 30,366 [28,742-31,142] | 3.01 [3.00-3.06] | 3.00 [2.98-3.02] | 1.00, 0.99, 1.00, 0.98, 1.01 |
| 2 | 4.45 | 1 | 6,261 [6,138-6,315] | 6,421 [6,106-6,513] | 4.80 [4.77-4.84] | 4.79 [4.78-4.80] | 1.00, 0.99, 1.00, 1.00, 1.00 |
| 2 | 4.44 | 4 | 22,885 [15,079-23,860] | 23,824 [23,221-24,101] | 4.96 [4.92-5.03] | 4.94 [4.90-4.99] | 1.00, 0.99, 1.00, 0.99, 0.99 |
| 5 | 10.46 | 1 | 3,537 [3,492-3,584] | 3,564 [3,536-3,591] | 10.83 [10.78-10.83] | 10.78 [10.78-10.80] | 1.00, 1.00, 1.00, 1.00, 1.00 |
| 5 | 10.46 | 4 | 13,730 [12,045-13,832] | 13,551 [13,207-13,837] | 10.91 [10.90-11.23] | 10.88 [10.86-10.94] | 1.00, 0.97, 1.00, 1.00, 1.00 |

Clause 1a (drain not slower) passes everywhere; clause 1b (read p50 lower, ranges apart) is "insufficient" at every delay and both ConcurrentBatches values, so the sweep's line is "no delay in the sweep met the rule" for cb 1 and cb 4. Nothing was lost in P4 or P5 at any delay. The read p50 grows with the round trip in both arms by the same amount: one claim costs about one round trip plus 0.4 to 0.5 ms in either mode, so what Lanes saves (preparation and the pool's connection reset) is below what this host can show even at a 10 ms round trip. The two msg/s ratios of 1.60 and 1.61 come from one slow Pooled repetition each (the low ends 21,954 and 15,079), not from a Lanes advantage.

**Verdict (lead, one host).** Lanes does not help at any round trip from 0.3 to 10.5 ms, at ConcurrentBatches 1 or 4. Not measured: ConcurrentBatches above 4, round trips above 10.5 ms, jitter or packet loss, a real remote server or a pooler. Owner decision K1 said to delete Lanes only if no delay helps; whether to delete it is the owner's call. Files: `benchmarks/Experiments/e10-pooled-vs-lanes/results/summary.md` and `delay-<d>ms/` (git-ignored).
