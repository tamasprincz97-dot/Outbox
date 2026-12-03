# E5: sustained churn and autovacuum settings

Spec: `docs/reviews/2026-11-08-research-corpus-vs-code.md` section 3 (E3 R1 vs R2). Docker must be running.
(Corrected 2026-12-02: `docs/reviews` was removed in `c685dd8` on 2026-11-17; the spec is in history, `git show
c685dd8^:docs/reviews/2026-11-08-research-corpus-vs-code.md`.)

```
dotnet run -c Release --project benchmarks/Experiments/e5-autovacuum
```

Writes `results/<utc-stamp>/summary.md`, `raw.csv` (one row per 5 s window per run), `environment.json` and `runs/*.{json,csv}`.

The parent process runs 6 fresh child processes per arm (about 38 minutes in total with the defaults; the benchmark rules want at least five runs per arm, and the order needs an even count). Process i runs the arms
in `--arms` order when i is even and reversed when odd (shipped, threshold, pgdefault; then pgdefault, threshold, shipped; ...),
the ABBA order generalised to three arms. The order is balanced only for an even `--processes`; an odd count prints a warning,
and the summary repeats it. `--arms shipped,pgdefault` runs a subset in the given order. Each child starts its own
`postgres:17-alpine` container (the same image as the local benchmark server) with fsync, synchronous_commit and full_page_writes on. A fresh
container is used instead of the shared server on 55432 because `autovacuum_naptime` is server-wide and each arm needs an unbloated table
and its own reloptions.

Each child runs these steps:
1. Applies the production migrations and seeds `--seed-rows` processed rows. The migrations set eight reloptions on the table (`OutboxSchema.ChurnStorageParameters` plus `vacuum_truncate = false`): vacuum and insert scale factors 0 with thresholds 1,000, analyze scale factor 0 with threshold 1,000, `autovacuum_vacuum_cost_delay = 0`. The shipped arm therefore vacuums after every 1,000 dead tuples or 1,000 inserts whatever the seed size. The seed sets `reltuples`, so it sets the pgdefault arm's triggers.
2. Runs `VACUUM ANALYZE` and `CHECKPOINT`.
3. Runs fixed-rate producers (Array writer) and one dispatch loop that uses the real `OutboxDispatcher` with a null publisher.
4. Runs the library's cleanup DELETE with cutoff now - retention, where retention = seed / rate.

| arm | reloptions | dead-tuple trigger | insert trigger |
|---|---|---|---|
| shipped | the migrations' ones, untouched | 1,000 | 1,000 |
| threshold | `ALTER TABLE ... SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = --threshold, autovacuum_vacuum_insert_scale_factor = 0, autovacuum_vacuum_insert_threshold = --threshold)`, the rest as shipped | `--threshold` (10,000) | `--threshold` (10,000) |
| pgdefault | `ALTER TABLE ... RESET (...)` of every reloption on the table, so PostgreSQL's defaults apply, `autovacuum_vacuum_cost_delay` 2 ms and `vacuum_truncate` on included | 50 + 0.2 x reltuples (120,050 with the 600k seed) | 1,000 + 0.2 x reltuples (121,000) |

Autovacuum vacuums the table when either trigger is crossed, checked once per `autovacuum_naptime`; the formulas are PostgreSQL 17's
(18 also scales the insert term by the unfrozen fraction and caps the dead one). The threshold arm moves both triggers to `--threshold`,
so at 500 msg/s (about 1,000 dead tuples and 500 inserts per second) it vacuums about every 10 s plus the naptime check, while
shipped (both triggers 1,000) vacuums at every naptime. The child prints the reloptions in effect (from `pg_class.reloptions`) and both triggers with
the seconds to reach each; the summary lists them per arm. A pgdefault child that finds a reloption left after the RESET stops.

Every 5 s the harness samples:
- read p50/p99/max from the `outbox.read_duration` meter
- pending row count
- table, `IX_outbox_messages_fresh` plus `IX_outbox_messages_due` and total index sizes
- `n_dead_tup`, autovacuum count and the current vacuum phase
- `pgstattuple_approx` dead and free %, and `pgstatindex` leaf density of the pending index
- `EXPLAIN (ANALYZE, BUFFERS)` of the fresh claim in a rolled-back transaction: time, shared blocks hit and read. The claim text is a
  copy of `OutboxLayoutSql.Single.FreshRead` with `LIMIT 100`; keep it in step with the library.
  The probe runs the locking claim (`FOR NO KEY UPDATE SKIP LOCKED`), so each probe takes an xid, sets xmax on up to 100 pending
  rows and hides them from the dispatcher until it rolls back. This is deliberate: it prices the real claim, and every arm pays it.
  The probe's `LIMIT` is fixed at 100 whatever `--batch` is.

At the end of each run it also collects an exact `pgstattuple` and the same claim probe, compared with the probe at the start.

`summary.md` lists the autovacuum runs seen on the table per run. The rule is per arm: an arm with a run that saw fewer than 3
gets "not enough vacuum cycles" in place of its numbers, and the other arms still get theirs. The hint says what to change:
`--duration` or `--naptime` for shipped, the same or a lower `--threshold` for threshold, and `--duration` or a smaller
`--seed-rows` for pgdefault (both its triggers grow with the seed).

Two diagnostic options for the claim-bound idea (section 1 of the second-pass ideas review of 2026-11-22; corrected
2026-12-02: this linked `docs/performance/ideas-review-2026-11-22-second-pass.md`, which was never committed to the
repository):
- `--pin-seconds N` (default 0): a separate session runs `BEGIN; SELECT txid_current();` at one third of the run, holds the
  xmin horizon for N seconds, then rolls back. raw.csv marks the windows inside the pin (`pinned`); runs/*.json has its start and end.
- `--claim after-last`: each window also explains the claim with `AND id > <highest id whose row is processed>`. This is the
  completed-prefix floor, a diagnostic only: the proposal bounds by the highest claimed id, which differs. The summary's
  claim-buffers table prints, next to the blocks hit, the rows each claim returned (the plan's top-node `Actual Rows`, at most
  100). The two EXPLAINs run one after the other while producers and the dispatcher run, and SKIP LOCKED passes over the
  dispatcher's locked rows, so the counts differ by timing (the smoke run showed more bounded rows than unbounded); only bounded
  rows below unbounded ones over many windows suggest the bound skipped pending rows. raw.csv has `claim_rows` and `bounded_rows`.

Drift is the median window p99 in the last third of the run divided by the median window p99 in the first third. Windows before 10 s are excluded.

The run is shortened from the spec's 1 to 2 hours to 100 s per process:
- The 600k-row seed models the stretch between two vacuums under PostgreSQL's default triggers (the pgdefault arm) in production. With 7-day retention that stretch lasts many hours.
- `autovacuum_naptime` is 15 s instead of PostgreSQL's 60 s, so the shipped and threshold arms get several vacuum cycles in 100 s.
- The pgdefault arm needs far longer. At 500 msg/s the table gains about 1,000 dead tuples/s (the dispatcher's UPDATE and the
  cleanup DELETE) and 500 inserts/s, so its dead-tuple trigger (120,050) is crossed after about 120 s and its insert trigger
  (121,000) after about 242 s. Page pruning lowers `n_dead_tup`, so the dead-tuple time is a lower bound and the insert trigger
  may drive. A cycle is the crossing rounded up to the next naptime check:

  | naptime | dead-tuple driven cycle | cycles in 600 s | insert driven cycle | cycles in 600 s | duration for 3 in the worst case |
  |---|---|---|---|---|---|
  | 15 s | 120 to 135 s | 4 | 242 to 257 s | 2 | 900 s (3 x 257 = 771 s) |
  | 60 s | 120 to 180 s | 3 to 5 | 242 to 302 s | 1 to 2 | 1,000 s (3 x 302 = 906 s) |

  So 600 s is not enough for a pgdefault verdict at either naptime; use `--duration 900` at 15 s and `--duration 1000` at 60 s.
  Vacuum time itself (throttled by the default 2 ms cost delay in this arm) adds to each cycle and is not counted above.
- Cleanup runs every 20 s instead of every 5 min.

`summary.md` flags every run with fewer than 3 autovacuum runs, and every run that did not keep the rate. A run kept the rate
when its achieved rate is within 5% of `--rate` and its backlog at the end (produced minus dispatched) is at most 2 s of
`--rate` (1,000 messages at 500 msg/s). An arm with a run that did not keep it still shows its numbers in the per-arm table,
each cell prefixed with `not comparable: rate not kept`, so it does not enter the read-p99 comparison.

Options: `--arms shipped,threshold,pgdefault --processes 6 --duration 100 --rate 500 --per-tx 10 --producers 4 --payload 512 --seed-rows 600000 --threshold 10000
--naptime 15 --sample 5 --batch 100 --cleanup 20 --image postgres:17-alpine --pin-seconds 0 --claim unbounded --completion mark`.

`--completion mark|delete|inline` (added 2026-12-02) sets the dispatcher's `AddOutboxCompletion`: `MarkProcessed`,
`DeleteMessage` or `DeleteInline`. The default is `mark`, which every earlier run used, so earlier commands measure the same.
With `delete` (and `inline` at the default 512 B payload) the dispatcher deletes each published row: dead tuples come from that
DELETE and from the cleanup DELETE of the seeded history, and the table shrinks as the seed ages out, so compare arms within one
completion mode and the modes by their before, during and after-pin windows.

Smoke, three arms in both orders (about 40 s): `--processes 2 --duration 3 --sample 1 --naptime 1 --rate 200 --seed-rows 2000 --threshold 500 --cleanup 2`.
One arm with the pin, about 35 s:
`--duration 30 --naptime 5 --rate 200 --seed-rows 20000 --sample 3 --pin-seconds 10 --claim after-last --child --arm threshold --index 0 --order 0 --out results/pin`
(create `results/pin/runs` first).
