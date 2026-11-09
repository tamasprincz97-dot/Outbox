# E1: index key for retry-waiting rows

Generated 2026-11-09 08:13:40Z by `dotnet run -c Release --project benchmarks/Experiments/e1-retry-index`, total wall time 04:42.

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
| 0 | separate | 3 | 0.033 / 0.035 / 0.045 | 0 / 0 / 0 | 0 / 0 / 0 | 0.068 / 0.070 / 0.075 | 210 / 210 / 210 | IX_e1_fresh |
| 0 | separate:due-worker | 3 | 0.032 / 0.034 / 0.035 | 0 / 0 / 0 | 0 / 0 / 0 | 0.034 / 0.036 / 0.037 | 1 / 1 / 1 | IX_e1_due |
| 0 | twostream | 3 | 0.107 / 0.108 / 0.121 | 0 / 0 / 0 | 0 / 0 / 0 | 0.155 / 0.163 / 0.171 | 211 / 211 / 211 | IX_e1_due+IX_e1_fresh |
| 0 | twostream+1 | 3 | 0.107 / 0.109 / 0.135 | 0 / 0 / 0 | 0 / 0 / 0 | 0.158 / 0.160 / 0.171 | 211 / 211 / 211 | IX_e1_due+IX_e1_fresh |

## Steady drain with waiting rows present

| Waiting | Arm | Conns | msg/s | Read p50 ms | Read p99 ms | Sampled claim buffers | WAL B/msg | Drain HOT % | Probes unserved | Probe latency p50 ms | Probe latency max ms |
|---:|---|---:|---|---|---|---|---|---|---|---|---|
| 0 | separate | 3 | 28995 / 29517 / 29999 | 0.889 / 0.939 / 0.948 | 1.473 / 1.605 / 1.825 | 1240 / 1258 / 1279 | 1805 / 1806 / 1808 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 27 / 28 / 31 | 58 / 59 / 62 |
| 0 | twostream | 2 | 10256 / 29846 / 30262 | 0.839 / 0.932 / 0.938 | 1.456 / 1.497 / 1.643 | 472 / 1301 / 1352 | 1805 / 1805 / 1809 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 3 / 17 | 7 / 8 / 62 |
| 0 | twostream+1 | 3 | 30490 / 33161 / 34601 | 1.109 / 1.118 / 1.136 | 1.987 / 2.003 / 2.456 | 1498 / 1674 / 1755 | 1787 / 1787 / 1801 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 2 / 2 / 2 | 7 / 8 / 8 |

### Extra worker during the steady drain (idle cost)

| Waiting | Arm | Claims/s | Empty claims % | Rows dispatched | Claim p50 ms |
|---:|---|---|---|---|---|
| 0 | separate | 21.7 / 21.9 / 22.0 | 72.7 / 73.2 / 73.6 | 200 / 200 / 200 | 0.460 / 0.481 / 0.486 |
| 0 | twostream+1 | 111.2 / 129.9 / 129.9 | 0.0 / 0.0 / 0.0 | 166800 / 194800 / 194800 | 1.109 / 1.144 / 1.153 |

## Retry UPDATE alone

| Waiting | Arm | Pass 1 WAL B/row | Pass 1 HOT % | Pass 2 WAL B/row | Pass 2 HOT % |
|---:|---|---|---|---|---|
| 0 | separate | 6194 / 6286 / 6343 | 0.0 / 0.0 / 0.0 | 916 / 920 / 922 | 0.0 / 0.0 / 0.0 |
| 0 | twostream | 4050 / 6267 / 6271 | 0.0 / 0.0 / 0.0 | 920 / 925 / 951 | 0.0 / 0.0 / 0.0 |
| 0 | twostream+1 | 6455 / 6674 / 6801 | 0.0 / 0.0 / 0.0 | 914 / 916 / 919 | 0.0 / 0.0 / 0.0 |

## Retry storm: fresh starvation

| Waiting | Arm | Conns | msg/s | Fresh probes unserved | Fresh wait p50 ms | Fresh wait max ms | Due retries served |
|---:|---|---:|---|---|---|---|---|
| 0 | separate | 3 | 36702 / 36757 / 37182 | 0 / 0 / 0 of 200 | 23 / 24 / 25 | 23 / 25 / 25 | 50000 / 50000 / 50000 of 50,000 |
| 0 | twostream | 2 | 27989 / 30080 / 30125 | 0 / 0 / 0 of 200 | 23 / 24 / 25 | 31 / 31 / 32 | 50000 / 50000 / 50000 of 50,000 |
| 0 | twostream+1 | 3 | 17925 / 23188 / 23434 | 0 / 0 / 0 of 200 | 24 / 24 / 26 | 25 / 25 / 26 | 33775 / 43500 / 43950 of 50,000 |

## Read latency distribution (all reads of all processes pooled)

Histogram buckets are ms upper bounds, powers of two from 0.125 to 64, then >64. Per-process p99 lists every process, sorted, to show spread and outliers.

| Waiting | Arm | Reads | p50 | p90 | p99 | p99.9 | max | Histogram (<=0.125 .. >64) | Per-process p99 |
|---:|---|---:|---:|---:|---:|---:|---:|---|---|
| 0 | separate | 14,276 | 0.924 | 1.212 | 1.647 | 2.465 | 5.016 | 0 0 621 8338 5265 46 6 0 0 0 0 | 1.47, 1.61, 1.82 |
| 0 | twostream | 10,566 | 0.916 | 1.182 | 1.527 | 2.482 | 3.686 | 0 0 0 6961 3577 28 0 0 0 0 0 | 1.46, 1.50, 1.64 |
| 0 | twostream+1 | 16,652 | 1.120 | 1.500 | 2.207 | 3.552 | 5.085 | 0 0 0 5488 10935 220 9 0 0 0 0 | 1.99, 2.00, 2.46 |

Raw data: `trials.csv` (one row per process), `reads.csv` (every claim), `environment.json`, `plans/*.json` (EXPLAIN JSON of repetition 0).
