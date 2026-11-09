# E1: index key for retry-waiting rows

Generated 2026-11-09 08:03:53Z by `dotnet run -c Release --project benchmarks/Experiments/e1-retry-index`, total wall time 13:52.

## Environment

- CPU: AMD Ryzen 9 9900X 12-Core Processor            , 24 logical cores; host memory 48294 MiB; OS: Microsoft Windows 10.0.26200; .NET 10.0.10; Npgsql 10.0.3.0
- Commit: 1189479e2655a2b7bb312239bc1c72e161dcdb70 (working tree dirty: True); library 1.2.0-preview.1+1189479e2655a2b7bb312239bc1c72e161dcdb70
- PostgreSQL: PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit
- Docker container: outbox-comparisons-pg; limits: image=postgres:17-alpine nanoCpus=0 memory=0 cpuset= (nanoCpus/memory 0 = unlimited); engine: ncpu=20 memTotal=33653682176 os=Docker Desktop server=29.5.3
- Settings: autovacuum=on, checkpoint_timeout=300 s, effective_cache_size=524288 8kB, fsync=on, full_page_writes=on, huge_pages=try, jit=on, max_connections=100, max_wal_size=1024 MB, random_page_cost=4, shared_buffers=16384 8kB, synchronous_commit=on, wal_compression=off, wal_level=replica, work_mem=4096 kB
- pg_test_fsync: see `environment.json` (`pgTestFsync`).

## Method

- Arms: `current` = library `IX_outbox_messages_pending (occurred_on_utc, id)` + the library's `ReadSql` (read by reflection). `coalesce` = the pending index replaced by `IX_e1_retry_key ((coalesce(next_retry_at,'-infinity')), occurred_on_utc, id)` with the same partial predicate, filter `coalesce(...) <= statement_timestamp()` and `ORDER BY coalesce(...), occurred_on_utc, id`. `coalesce+clock_timestamp` (EXPLAIN only, same index and data as `coalesce`) keeps the library's volatile `clock_timestamp()`, which cannot be an index condition. `twostream` = `IX_e1_fresh (occurred_on_utc, id) WHERE ... AND next_retry_at IS NULL` plus `IX_e1_due (next_retry_at, occurred_on_utc, id) WHERE ... AND next_retry_at IS NOT NULL`; one statement claims up to ceil(25 %) of the batch from due retries (by next_retry_at, due <= statement_timestamp()), fills with fresh rows (by occurred_on_utc), then gives any free slots to further due retries.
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
| 0 | coalesce | 3 | 0.033 / 0.037 / 0.040 | 0 / 0 / 0 | 0 / 0 / 0 | 0.080 / 0.084 / 0.084 | 210 / 210 / 210 | IX_e1_retry_key |
| 0 | coalesce+clock_timestamp | 3 | 0.027 / 0.035 / 0.040 | 0 / 0 / 0 | 0 / 0 / 0 | 0.068 / 0.075 / 0.080 | 210 / 210 / 210 | same |
| 0 | current | 3 | 0.038 / 0.038 / 0.044 | 0 / 0 / 0 | 0 / 0 / 0 | 0.067 / 0.068 / 0.070 | 210 / 210 / 210 | IX_outbox_messages_pending |
| 0 | twostream | 3 | 0.109 / 0.110 / 0.113 | 0 / 0 / 0 | 0 / 0 / 0 | 0.160 / 0.162 / 0.166 | 211 / 211 / 211 | IX_e1_due+IX_e1_fresh |
| 50,000 | coalesce | 3 | 0.038 / 0.038 / 0.043 | 3 / 3 / 3 | 0 / 0 / 0 | 0.083 / 0.088 / 0.093 | 212 / 212 / 212 | IX_e1_retry_key |
| 50,000 | coalesce+clock_timestamp | 3 | 4.189 / 5.069 / 6.781 | 4151 / 4151 / 4151 | 50000 / 50000 / 50000 | 0.071 / 0.073 / 0.080 | 212 / 212 / 212 | same |
| 50,000 | current | 3 | 4.197 / 4.369 / 4.961 | 4095 / 4095 / 4095 | 50000 / 50000 / 50000 | 4.265 / 4.767 / 4.981 | 4302 / 4302 / 4302 | IX_outbox_messages_pending |
| 50,000 | twostream | 3 | 0.117 / 0.119 / 0.121 | 7 / 7 / 7 | 0 / 0 / 0 | 0.163 / 0.164 / 0.166 | 213 / 213 / 213 | IX_e1_due+IX_e1_fresh |
| 200,000 | coalesce | 3 | 0.037 / 0.041 / 0.042 | 3 / 3 / 3 | 0 / 0 / 0 | 0.081 / 0.082 / 0.094 | 213 / 213 / 213 | IX_e1_retry_key |
| 200,000 | coalesce+clock_timestamp | 3 | 27.242 / 27.554 / 27.697 | 16592 / 16592 / 16592 | 200000 / 200000 / 200000 | 0.072 / 0.072 / 0.075 | 213 / 213 / 213 | same |
| 200,000 | current | 3 | 26.374 / 26.426 / 26.676 | 16373 / 16373 / 16373 | 200000 / 200000 / 200000 | 35.225 / 35.612 / 35.874 | 16581 / 16581 / 16581 | IX_outbox_messages_pending |
| 200,000 | twostream | 3 | 0.115 / 0.115 / 0.117 | 7 / 7 / 7 | 0 / 0 / 0 | 0.162 / 0.165 / 0.166 | 214 / 214 / 214 | IX_e1_due+IX_e1_fresh |

## Steady drain with waiting rows present

| Waiting | Arm | msg/s | Read p50 ms | Read p99 ms | Sampled claim buffers | WAL B/msg | Drain HOT % | Probes unserved | Probe latency p50 ms | Probe latency max ms |
|---:|---|---|---|---|---|---|---|---|---|---|
| 0 | coalesce | 26970 / 28578 / 28749 | 1.056 / 1.175 / 1.188 | 2.372 / 2.518 / 3.317 | 2112 / 2411 / 2475 | 1858 / 1858 / 1910 | 0.0 / 0.0 / 0.0 | 200 / 200 / 200 of 200 | n/a | n/a |
| 0 | current | 10009 / 28342 / 28450 | 0.948 / 1.298 / 1.362 | 2.029 / 2.558 / 3.915 | 1070 / 2660 / 2790 | 1796 / 1814 / 1848 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 3 / 15 | 8 / 9 / 74 |
| 0 | twostream | 19751 / 29348 / 30399 | 0.901 / 0.911 / 1.000 | 1.383 / 1.546 / 1.806 | 904 / 988 / 1292 | 1752 / 1807 / 1862 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 3 / 4 | 7 / 7 / 26 |
| 50,000 | coalesce | 10291 / 26556 / 28856 | 0.831 / 1.021 / 1.185 | 1.582 / 2.372 / 2.731 | 660 / 1754 / 2518 | 1859 / 1866 / 1876 | 0.0 / 0.0 / 0.0 | 200 / 200 / 200 of 200 | n/a | n/a |
| 50,000 | current | 15167 / 15852 / 16280 | 5.687 / 5.746 / 5.842 | 9.282 / 9.695 / 10.045 | 5615 / 5732 / 5753 | 1785 / 1791 / 1798 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 5 / 5 / 6 | 15 / 17 / 41 |
| 50,000 | twostream | 13206 / 24368 / 28756 | 1.105 / 1.155 / 1.226 | 1.955 / 1.977 / 2.137 | 694 / 1098 / 1258 | 1783 / 1819 / 1836 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 3 / 5 | 8 / 10 / 58 |
| 200,000 | coalesce | 28575 / 28583 / 28907 | 1.009 / 1.156 / 1.195 | 2.348 / 2.465 / 3.937 | 1748 / 2529 / 2547 | 1884 / 1884 / 1915 | 0.0 / 0.0 / 0.0 | 200 / 200 / 200 of 200 | n/a | n/a |
| 200,000 | current | 3133 / 3179 / 3270 | 53.272 / 55.148 / 55.816 | 60.525 / 62.141 / 62.270 | 16876 / 16902 / 16914 | 2081 / 2100 / 2109 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 42 / 46 / 47 | 3516 / 4087 / 4097 |
| 200,000 | twostream | 18045 / 22288 / 28322 | 1.036 / 1.161 / 1.232 | 1.602 / 1.867 / 2.006 | 573 / 1017 / 1264 | 1787 / 1839 / 1874 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 3 / 4 / 5 | 7 / 65 / 294 |

## Retry UPDATE alone

| Waiting | Arm | Pass 1 WAL B/row | Pass 1 HOT % | Pass 2 WAL B/row | Pass 2 HOT % |
|---:|---|---|---|---|---|
| 0 | coalesce | 5577 / 6195 / 6254 | 0.0 / 0.0 / 0.0 | 917 / 918 / 935 | 0.0 / 0.0 / 0.0 |
| 0 | current | 4852 / 6088 / 6185 | 0.0 / 0.6 / 1.4 | 898 / 907 / 923 | 1.3 / 2.4 / 2.5 |
| 0 | twostream | 3362 / 6103 / 6348 | 0.0 / 0.0 / 0.0 | 916 / 923 / 935 | 0.0 / 0.0 / 0.0 |
| 50,000 | coalesce | 5026 / 6285 / 6306 | 0.0 / 0.0 / 0.0 | 956 / 959 / 960 | 0.0 / 0.0 / 0.0 |
| 50,000 | current | 5049 / 5681 / 5931 | 0.4 / 0.5 / 1.0 | 897 / 903 / 920 | 1.5 / 2.1 / 2.5 |
| 50,000 | twostream | 5431 / 6092 / 6261 | 0.0 / 0.0 / 0.0 | 955 / 956 / 960 | 0.0 / 0.0 / 0.0 |
| 200,000 | coalesce | 6546 / 6670 / 6749 | 0.0 / 0.0 / 0.0 | 951 / 957 / 958 | 0.0 / 0.0 / 0.0 |
| 200,000 | current | 4887 / 5017 / 5017 | 0.8 / 0.9 / 1.8 | 900 / 902 / 928 | 1.7 / 1.9 / 1.9 |
| 200,000 | twostream | 6155 / 6248 / 6640 | 0.0 / 0.0 / 0.0 | 951 / 953 / 957 | 0.0 / 0.0 / 0.0 |

## Retry storm: fresh starvation

| Waiting | Arm | msg/s | Fresh probes unserved | Fresh wait p50 ms | Fresh wait max ms | Due retries served |
|---:|---|---|---|---|---|---|
| 0 | coalesce | 18224 / 25647 / 30659 | 0 / 0 / 0 of 200 | 23 / 23 / 23 | 23 / 23 / 23 | 0 / 0 / 0 of 50,000 |
| 0 | current | 26190 / 27283 / 29093 | 0 / 0 / 0 of 200 | 1412 / 1441 / 1444 | 1414 / 1442 / 1447 | 50000 / 50000 / 50000 of 50,000 |
| 0 | twostream | 27388 / 29884 / 29895 | 0 / 0 / 0 of 200 | 24 / 26 / 26 | 32 / 35 / 43 | 50000 / 50000 / 50000 of 50,000 |
| 50,000 | coalesce | 19048 / 30588 / 30943 | 0 / 0 / 0 of 200 | 22 / 24 / 25 | 23 / 24 / 26 | 0 / 0 / 0 of 50,000 |
| 50,000 | current | 9508 / 14688 / 16381 | 0 / 0 / 0 of 200 | 2686 / 2979 / 3868 | 2690 / 2979 / 3871 | 50000 / 50000 / 50000 of 50,000 |
| 50,000 | twostream | 17892 / 29747 / 29778 | 0 / 0 / 0 of 200 | 23 / 24 / 25 | 30 / 31 / 41 | 33575 / 50000 / 50000 of 50,000 |
| 200,000 | coalesce | 30161 / 30353 / 30680 | 0 / 0 / 0 of 200 | 23 / 23 / 25 | 24 / 24 / 25 | 0 / 0 / 0 of 50,000 |
| 200,000 | current | 2822 / 2830 / 2850 | 200 / 200 / 200 of 200 | n/a | n/a | 21300 / 21300 / 21500 of 50,000 |
| 200,000 | twostream | 9220 / 12913 / 30263 | 0 / 0 / 0 of 200 | 24 / 25 / 25 | 31 / 34 / 40 | 17300 / 26475 / 50000 of 50,000 |

## Read latency distribution (all reads of all processes pooled)

Histogram buckets are ms upper bounds, powers of two from 0.125 to 64, then >64. Per-process p99 lists every process, sorted, to show spread and outliers.

| Waiting | Arm | Reads | p50 | p90 | p99 | p99.9 | max | Histogram (<=0.125 .. >64) | Per-process p99 |
|---:|---|---:|---:|---:|---:|---:|---:|---|---|
| 0 | coalesce | 12,660 | 1.140 | 1.652 | 2.779 | 4.469 | 5.359 | 0 0 0 4511 7688 429 32 0 0 0 0 | 2.37, 2.52, 3.32 |
| 0 | current | 10,031 | 1.235 | 1.834 | 3.247 | 4.740 | 5.428 | 0 0 0 3043 6437 510 41 0 0 0 0 | 2.03, 2.56, 3.92 |
| 0 | twostream | 11,931 | 0.933 | 1.185 | 1.589 | 2.517 | 3.853 | 0 0 0 7792 4098 41 0 0 0 0 0 | 1.38, 1.55, 1.81 |
| 50,000 | coalesce | 9,865 | 1.032 | 1.575 | 2.477 | 4.440 | 5.319 | 0 0 0 4575 5082 197 11 0 0 0 0 | 1.58, 2.37, 2.73 |
| 50,000 | current | 7,101 | 5.750 | 7.484 | 9.661 | 11.324 | 16.601 | 0 0 0 0 0 0 6656 439 6 0 0 | 9.28, 9.70, 10.05 |
| 50,000 | twostream | 9,959 | 1.169 | 1.454 | 2.012 | 3.219 | 4.094 | 0 0 0 1421 8433 101 4 0 0 0 0 | 1.96, 1.98, 2.14 |
| 200,000 | coalesce | 12,917 | 1.097 | 1.642 | 3.202 | 5.171 | 6.221 | 0 0 0 4903 7534 435 45 0 0 0 0 | 2.35, 2.47, 3.94 |
| 200,000 | current | 1,442 | 54.794 | 58.526 | 61.432 | 85.819 | 85.819 | 0 0 0 0 0 0 0 0 1 1434 7 | 60.53, 62.14, 62.27 |
| 200,000 | twostream | 10,308 | 1.143 | 1.458 | 1.892 | 2.649 | 3.842 | 0 0 0 1859 8376 73 0 0 0 0 0 | 1.60, 1.87, 2.01 |

Raw data: `trials.csv` (one row per process), `reads.csv` (every claim), `environment.json`, `plans/*.json` (EXPLAIN JSON of repetition 0).
