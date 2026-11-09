# E1: index key for retry-waiting rows

Generated 2026-11-09 08:23:21Z by `dotnet run -c Release --project benchmarks/Experiments/e1-retry-index`, total wall time 05:00.

## Environment

- CPU: AMD Ryzen 9 9900X 12-Core Processor            , 24 logical cores; host memory 48294 MiB; OS: Microsoft Windows 10.0.26200; .NET 10.0.10; Npgsql 10.0.3.0
- Commit: 1189479e2655a2b7bb312239bc1c72e161dcdb70 (working tree dirty: True); library 1.2.0-preview.1+1189479e2655a2b7bb312239bc1c72e161dcdb70
- PostgreSQL: PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit
- Docker container: outbox-comparisons-pg; limits: image=postgres:17-alpine nanoCpus=0 memory=0 cpuset= (nanoCpus/memory 0 = unlimited); engine: ncpu=20 memTotal=33653682176 os=Docker Desktop server=29.5.3
- Settings: autovacuum=on, checkpoint_timeout=300 s, effective_cache_size=524288 8kB, fsync=on, full_page_writes=on, huge_pages=try, jit=on, max_connections=100, max_wal_size=1024 MB, random_page_cost=4, shared_buffers=16384 8kB, synchronous_commit=on, wal_compression=off, wal_level=replica, work_mem=4096 kB
- pg_test_fsync: see `environment.json` (`pgTestFsync`).

## Method

- Arms: `current` = library `IX_outbox_messages_pending (occurred_on_utc, id)` + the library's `ReadSql` (read by reflection). `coalesce` = the pending index replaced by `IX_e1_retry_key ((coalesce(next_retry_at,'-infinity')), occurred_on_utc, id)` with the same partial predicate, filter `coalesce(...) <= statement_timestamp()` and `ORDER BY coalesce(...), occurred_on_utc, id`. `coalesce+clock_timestamp` (EXPLAIN only, same index and data as `coalesce`) keeps the library's volatile `clock_timestamp()`, which cannot be an index condition. `twostream` = `IX_e1_fresh (occurred_on_utc, id) WHERE ... AND next_retry_at IS NULL` plus `IX_e1_due (next_retry_at, occurred_on_utc, id) WHERE ... AND next_retry_at IS NOT NULL`; one statement claims up to ceil(25 %) of the batch from due retries (by next_retry_at, due <= statement_timestamp()), fills with fresh rows (by occurred_on_utc), then gives any free slots to further due retries. `separate` = the twostream indexes, but the 2 regular workers claim only fresh rows (`... AND next_retry_at IS NULL ORDER BY occurred_on_utc, id LIMIT n FOR UPDATE SKIP LOCKED`) and one extra worker on its own connection, a background retry loop, claims only due retries (`next_retry_at <= statement_timestamp() ORDER BY next_retry_at, occurred_on_utc, id`), sleeping 50 ms after an empty claim; its plan rows are `separate` (fresh claim) and `separate:due-worker` (due claim). `twostream+1` = twostream with the same extra worker, every worker running the twostream claim.
- Fairness: `separate` and `twostream+1` use 3 connections, the other arms 2 (column Conns). Compare `separate` with `twostream+1` for like for like; against plain `twostream` it has one more connection's worth of claim capacity. Extra-worker columns: its claims, the share that came back empty (idle polling), rows it dispatched, and its claim p50. Read p50/p99 pool every worker's claims, including the extra worker's (cheap) empty polls.
- Each trial is a fresh process on a truncated table: seed W waiting rows (occurred 2 h ago, next_retry_at +1 day), VACUUM ANALYZE, EXPLAIN (ANALYZE, BUFFERS) the empty claim; add a ready backlog of 20,000 rows, VACUUM ANALYZE, EXPLAIN the claim (LIMIT 100); each EXPLAIN is the median of 5 rolled-back runs.
- Steady drain for 15 s with 2 workers (one connection each, prepared statements, batch 100): claim, then the library's CompleteSql/RetrySql, COMMIT, then insert as many fresh rows, so the backlog never drains. 1.0 % of messages are retried with a 1 h delay (they join the waiting set). No broker: publishing costs nothing, which isolates the database. Read latency = client-side time of the claim statement including reading the rows.
- Starvation: 200 probe rows whose next_retry_at falls 2..7 s into the drain and whose occurred_on_utc lies inside the backlog's span. Latency = processed_on_utc - next_retry_at; unserved = still pending at the end.
- WAL B/msg = WAL insert LSN delta over the drain / dispatched messages; it includes the refill INSERTs, which are identical across arms. CHECKPOINT precedes the drain. Drain HOT % is from pg_stat_user_tables (completions are never HOT: processed_on_utc is in the partial predicate).
- Retry write: the library's RetrySql on 2,000 ready rows in transactions of 100, alone on the server. Pass 1 right after CHECKPOINT on densely seeded pages; pass 2 on the same rows after VACUUM, which gives HOT room. HOT % from pg_stat_get_xact_tuples_hot_updated.
- Retry storm (after the retry-write step, same process; skip with `--due 0`): 50,000 due retries (occurred 90 min ago, due 1 min ago) and 200 fresh probe rows (occurred 30 min ago, so ahead of the backlog), then a 8 s drain as above. Fresh wait = processed_on_utc - drain start; due served shows how many retries got through meanwhile.
- Interleaving: per repetition, levels in shuffled order and arms shuffled within a level (seed 20261108). 3 processes per arm and level.
- Deviation from the spec (docs/reviews/2026-11-08-research-corpus-vs-code.md section 3): 3 processes per arm instead of 5, and a 20 s drain, to fit the ~15 minute budget. Raise with `--reps 5 --seconds 40` for a confirmatory run.

Cells are min / median / max across processes.

## Claim plan (EXPLAIN ANALYZE, BUFFERS)

| Waiting | Arm | n | Empty claim ms | Empty claim buffers | Empty: rows removed by filter | Claim ms (backlog) | Claim buffers | Index |
|---:|---|---:|---|---|---|---|---|---|
| 200,000 | separate | 3 | 0.026 / 0.027 / 0.027 | 1 / 1 / 1 | 0 / 0 / 0 | 0.074 / 0.074 / 0.077 | 211 / 211 / 211 | IX_e1_fresh |
| 200,000 | separate:due-worker | 3 | 0.036 / 0.039 / 0.042 | 3 / 3 / 3 | 0 / 0 / 0 | 0.036 / 0.036 / 0.041 | 3 / 3 / 3 | IX_e1_due |
| 200,000 | twostream | 3 | 0.118 / 0.118 / 0.119 | 7 / 7 / 7 | 0 / 0 / 0 | 0.164 / 0.165 / 0.177 | 214 / 214 / 214 | IX_e1_due+IX_e1_fresh |
| 200,000 | twostream+1 | 3 | 0.113 / 0.117 / 0.154 | 7 / 7 / 7 | 0 / 0 / 0 | 0.162 / 0.169 / 0.180 | 214 / 214 / 214 | IX_e1_due+IX_e1_fresh |

## Steady drain with waiting rows present

| Waiting | Arm | Conns | msg/s | Read p50 ms | Read p99 ms | Sampled claim buffers | WAL B/msg | Drain HOT % | Probes unserved | Probe latency p50 ms | Probe latency max ms |
|---:|---|---:|---|---|---|---|---|---|---|---|---|
| 200,000 | separate | 3 | 19563 / 29277 / 30178 | 0.847 / 0.868 / 0.978 | 1.514 / 1.715 / 1.724 | 919 / 954 / 1249 | 1772 / 1831 / 1861 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 25 / 29 / 32 | 61 / 63 / 64 |
| 200,000 | twostream | 2 | 12701 / 23026 / 27935 | 1.105 / 1.130 / 1.276 | 1.675 / 2.086 / 2.204 | 676 / 1080 / 1206 | 1806 / 1841 / 1873 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 5 / 54 | 10 / 30 / 2527 |
| 200,000 | twostream+1 | 3 | 22972 / 38436 / 39526 | 1.131 / 1.369 / 1.455 | 1.917 / 2.549 / 2.719 | 808 / 1710 / 1778 | 1810 / 1814 / 1876 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 3 / 5 | 7 / 8 / 31 |

### Extra worker during the steady drain (idle cost)

| Waiting | Arm | Claims/s | Empty claims % | Rows dispatched | Claim p50 ms |
|---:|---|---|---|---|---|
| 200,000 | separate | 21.7 / 21.7 / 22.0 | 71.7 / 72.7 / 73.8 | 200 / 200 / 200 | 0.434 / 0.454 / 0.488 |
| 200,000 | twostream+1 | 77.1 / 129.2 / 132.2 | 0.0 / 0.0 / 0.0 | 115700 / 193800 / 198300 | 1.117 / 1.419 / 1.476 |

## Retry UPDATE alone

| Waiting | Arm | Pass 1 WAL B/row | Pass 1 HOT % | Pass 2 WAL B/row | Pass 2 HOT % |
|---:|---|---|---|---|---|
| 200,000 | separate | 6257 / 6508 / 6828 | 0.0 / 0.0 / 0.0 | 956 / 958 / 962 | 0.0 / 0.0 / 0.0 |
| 200,000 | twostream | 6077 / 6305 / 6586 | 0.0 / 0.0 / 0.0 | 952 / 952 / 953 | 0.0 / 0.0 / 0.0 |
| 200,000 | twostream+1 | 6181 / 6856 / 6917 | 0.0 / 0.0 / 0.0 | 950 / 951 / 952 | 0.0 / 0.0 / 0.0 |

## Retry storm: fresh starvation

| Waiting | Arm | Conns | msg/s | Fresh probes unserved | Fresh wait p50 ms | Fresh wait max ms | Due retries served |
|---:|---|---:|---|---|---|---|---|
| 200,000 | separate | 3 | 23838 / 36952 / 37188 | 0 / 0 / 0 of 200 | 24 / 25 / 27 | 25 / 26 / 28 | 50000 / 50000 / 50000 of 50,000 |
| 200,000 | twostream | 2 | 26003 / 29059 / 29403 | 0 / 0 / 0 of 200 | 24 / 26 / 27 | 31 / 34 / 34 | 48775 / 50000 / 50000 of 50,000 |
| 200,000 | twostream+1 | 3 | 22236 / 40848 / 41243 | 0 / 0 / 0 of 200 | 25 / 25 / 26 | 25 / 26 / 27 | 41725 / 50000 / 50000 of 50,000 |

## Read latency distribution (all reads of all processes pooled)

Histogram buckets are ms upper bounds, powers of two from 0.125 to 64, then >64. Per-process p99 lists every process, sorted, to show spread and outliers.

| Waiting | Arm | Reads | p50 | p90 | p99 | p99.9 | max | Histogram (<=0.125 .. >64) | Per-process p99 |
|---:|---|---:|---:|---:|---:|---:|---:|---|---|
| 200,000 | separate | 12,858 | 0.888 | 1.173 | 1.699 | 2.413 | 5.961 | 0 0 685 8540 3598 29 6 0 0 0 0 | 1.51, 1.72, 1.72 |
| 200,000 | twostream | 9,553 | 1.169 | 1.487 | 2.053 | 3.102 | 3.834 | 0 0 0 1700 7739 114 0 0 0 0 0 | 1.67, 2.09, 2.20 |
| 200,000 | twostream+1 | 15,187 | 1.304 | 1.850 | 2.596 | 3.626 | 4.450 | 0 0 0 1321 13050 803 13 0 0 0 0 | 1.92, 2.55, 2.72 |

Raw data: `trials.csv` (one row per process), `reads.csv` (every claim), `environment.json`, `plans/*.json` (EXPLAIN JSON of repetition 0).
