# E5: sustained churn and autovacuum settings

Spec: `docs/reviews/2026-11-08-research-corpus-vs-code.md` section 3 (E3 R1 vs R2). Docker must be running.

```
dotnet run -c Release --project benchmarks/Experiments/e5-autovacuum
```

Writes `results/<utc-stamp>/summary.md`, `raw.csv` (one row per 5 s window per run), `environment.json` and `runs/*.{json,csv}`.

The parent process runs 3 fresh child processes per arm in ABBA order (about 14 minutes in total). Each child starts its own
`postgres:17-alpine` container (the same image as the local benchmark server) with fsync, synchronous_commit and full_page_writes on. A fresh
container is used instead of the shared server on 55432 because `autovacuum_naptime` is server-wide and each arm needs an unbloated table
and its own reloptions.

Each child runs these steps:
1. Applies the production migrations and seeds `--seed-rows` processed rows. This retained history sets the default arm's trigger at 0.2 x seed dead tuples.
2. Runs `VACUUM ANALYZE` and `CHECKPOINT`.
3. Runs fixed-rate producers (Array writer) and one dispatch loop that uses the real `OutboxDispatcher` with a null publisher.
4. Runs the library's cleanup DELETE with cutoff now - retention, where retention = seed / rate.

| arm | reloptions |
|---|---|
| default | none |
| tuned | `autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = --threshold` |

Every 5 s the harness samples:
- read p50/p99/max from the `outbox.read_duration` meter
- pending row count
- table, `IX_outbox_messages_fresh` plus `IX_outbox_messages_due` and total index sizes
- `n_dead_tup`, autovacuum count and the current vacuum phase
- `pgstattuple_approx` dead and free %, and `pgstatindex` leaf density of the pending index

At the end of each run it also collects an exact `pgstattuple` and an `EXPLAIN (ANALYZE, BUFFERS)` of the dispatch read, compared with the same probe at the start.
Drift is the median window p99 in the last third of the run divided by the median window p99 in the first third. Windows before 10 s are excluded.

The run is shortened from the spec's 1 to 2 hours to 100 s per process:
- The 600k-row seed models the stretch between two default-setting vacuums in production. With 7-day retention that stretch lasts many hours.
- `autovacuum_naptime` is 15 s instead of 60 s, so the tuned arm gets several vacuum cycles in 100 s.
- Cleanup runs every 20 s instead of every 5 min.

`summary.md` flags a default run that autovacuumed (seed too small), a tuned run that never did, and producer lag or backlog.

Options: `--processes 3 --duration 100 --rate 500 --per-tx 10 --producers 4 --payload 512 --seed-rows 600000 --threshold 10000
--naptime 15 --sample 5 --batch 100 --cleanup 20 --image postgres:17-alpine`.
