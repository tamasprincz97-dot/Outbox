# E1: index key for retry-waiting rows

Generated 2026-11-09 08:18:16Z by `dotnet run -c Release --project benchmarks/Experiments/e1-retry-index`, total wall time 04:27.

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
| 50,000 | separate | 3 | 0.024 / 0.024 / 0.026 | 1 / 1 / 1 | 0 / 0 / 0 | 0.070 / 0.071 / 0.073 | 210 / 210 / 210 | IX_e1_fresh |
| 50,000 | separate:due-worker | 3 | 0.034 / 0.034 / 0.035 | 3 / 3 / 3 | 0 / 0 / 0 | 0.034 / 0.034 / 0.036 | 3 / 3 / 3 | IX_e1_due |
| 50,000 | twostream | 3 | 0.114 / 0.115 / 0.117 | 7 / 7 / 7 | 0 / 0 / 0 | 0.164 / 0.166 / 0.167 | 213 / 213 / 213 | IX_e1_due+IX_e1_fresh |
| 50,000 | twostream+1 | 3 | 0.101 / 0.109 / 0.117 | 7 / 7 / 7 | 0 / 0 / 0 | 0.153 / 0.162 / 0.163 | 213 / 213 / 213 | IX_e1_due+IX_e1_fresh |

## Steady drain with waiting rows present

| Waiting | Arm | Conns | msg/s | Read p50 ms | Read p99 ms | Sampled claim buffers | WAL B/msg | Drain HOT % | Probes unserved | Probe latency p50 ms | Probe latency max ms |
|---:|---|---:|---|---|---|---|---|---|---|---|---|
| 50,000 | separate | 3 | 18501 / 18968 / 19770 | 0.769 / 0.811 / 0.854 | 1.405 / 1.410 / 1.713 | 617 / 655 / 894 | 1758 / 1764 / 1769 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 21 / 22 / 25 | 63 / 64 / 64 |
| 50,000 | twostream | 2 | 28672 / 28844 / 29085 | 1.113 / 1.210 / 1.216 | 1.797 / 1.801 / 1.878 | 987 / 1277 / 1286 | 1817 / 1819 / 1852 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 3 / 3 | 8 / 8 / 9 |
| 50,000 | twostream+1 | 3 | 38292 / 39276 / 39407 | 1.392 / 1.395 / 1.466 | 2.529 / 2.785 / 2.999 | 1709 / 1724 / 1736 | 1796 / 1799 / 1800 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 2 / 3 / 3 | 7 / 8 / 8 |

### Extra worker during the steady drain (idle cost)

| Waiting | Arm | Claims/s | Empty claims % | Rows dispatched | Claim p50 ms |
|---:|---|---|---|---|---|
| 50,000 | separate | 21.0 / 21.8 / 22.2 | 69.8 / 70.3 / 71.6 | 200 / 200 / 200 | 0.463 / 0.464 / 0.487 |
| 50,000 | twostream+1 | 128.9 / 131.1 / 132.1 | 0.0 / 0.0 / 0.0 | 193300 / 196700 / 198200 | 1.406 / 1.427 / 1.442 |

## Retry UPDATE alone

| Waiting | Arm | Pass 1 WAL B/row | Pass 1 HOT % | Pass 2 WAL B/row | Pass 2 HOT % |
|---:|---|---|---|---|---|
| 50,000 | separate | 5533 / 5617 / 6089 | 0.0 / 0.0 / 0.0 | 957 / 964 / 976 | 0.0 / 0.0 / 0.0 |
| 50,000 | twostream | 6209 / 6282 / 6325 | 0.0 / 0.0 / 0.0 | 953 / 956 / 974 | 0.0 / 0.0 / 0.0 |
| 50,000 | twostream+1 | 4746 / 6797 / 6966 | 0.0 / 0.0 / 0.0 | 949 / 951 / 957 | 0.0 / 0.0 / 0.0 |

## Retry storm: fresh starvation

| Waiting | Arm | Conns | msg/s | Fresh probes unserved | Fresh wait p50 ms | Fresh wait max ms | Due retries served |
|---:|---|---:|---|---|---|---|---|
| 50,000 | separate | 3 | 10439 / 36261 / 36692 | 0 / 0 / 0 of 200 | 24 / 24 / 25 | 24 / 25 / 25 | 26800 / 50000 / 50000 of 50,000 |
| 50,000 | twostream | 2 | 19037 / 29198 / 29707 | 0 / 0 / 0 of 200 | 24 / 24 / 26 | 32 / 32 / 34 | 35725 / 50000 / 50000 of 50,000 |
| 50,000 | twostream+1 | 3 | 22343 / 39698 / 41220 | 0 / 0 / 0 of 200 | 24 / 24 / 26 | 24 / 25 / 27 | 41925 / 50000 / 50000 of 50,000 |

## Read latency distribution (all reads of all processes pooled)

Histogram buckets are ms upper bounds, powers of two from 0.125 to 64, then >64. Per-process p99 lists every process, sorted, to show spread and outliers.

| Waiting | Arm | Reads | p50 | p90 | p99 | p99.9 | max | Histogram (<=0.125 .. >64) | Per-process p99 |
|---:|---|---:|---:|---:|---:|---:|---:|---|---|
| 50,000 | separate | 9,576 | 0.810 | 1.026 | 1.494 | 2.469 | 5.420 | 0 0 615 7787 1148 20 6 0 0 0 0 | 1.41, 1.41, 1.71 |
| 50,000 | twostream | 12,997 | 1.169 | 1.462 | 1.821 | 2.578 | 3.974 | 0 0 0 1828 11101 68 0 0 0 0 0 | 1.80, 1.80, 1.88 |
| 50,000 | twostream+1 | 17,585 | 1.413 | 1.894 | 2.829 | 4.278 | 17.121 | 0 0 0 738 15637 1184 24 1 1 0 0 | 2.53, 2.78, 3.00 |

Raw data: `trials.csv` (one row per process), `reads.csv` (every claim), `environment.json`, `plans/*.json` (EXPLAIN JSON of repetition 0).
