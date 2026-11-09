# E1: index key for retry-waiting rows

Generated 2026-11-08 20:04:15Z by `dotnet run -c Release --project benchmarks/Experiments/e1-retry-index`, total wall time 11:01.

## Environment

- CPU: AMD Ryzen 9 9900X 12-Core Processor            , 24 logical cores; host memory 48294 MiB; OS: Microsoft Windows 10.0.26200; .NET 10.0.10; Npgsql 10.0.3.0
- Commit: c7d4ab70dc38964ea8015c12d2da7b35f80c6cd6 (working tree dirty: True); library 1.2.0-preview.1+c7d4ab70dc38964ea8015c12d2da7b35f80c6cd6
- PostgreSQL: PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit
- Docker container: outbox-comparisons-pg; limits: image=postgres:17-alpine nanoCpus=0 memory=0 cpuset= (nanoCpus/memory 0 = unlimited); engine: ncpu=20 memTotal=33653682176 os=Docker Desktop server=29.5.3
- Settings: autovacuum=on, checkpoint_timeout=300 s, effective_cache_size=524288 8kB, fsync=on, full_page_writes=on, huge_pages=try, jit=on, max_connections=100, max_wal_size=1024 MB, random_page_cost=4, shared_buffers=16384 8kB, synchronous_commit=on, wal_compression=off, wal_level=replica, work_mem=4096 kB
- pg_test_fsync: see `environment.json` (`pgTestFsync`).

## Method

- Arms: `current` = library `IX_outbox_messages_pending (occurred_on_utc, id)` + the library's `ReadSql` (read by reflection). `coalesce` = the pending index replaced by `IX_e1_retry_key ((coalesce(next_retry_at,'-infinity')), occurred_on_utc, id)` with the same partial predicate, filter `coalesce(...) <= statement_timestamp()` and `ORDER BY coalesce(...), occurred_on_utc, id`. `coalesce+clock_timestamp` (EXPLAIN only, same index and data as `coalesce`) keeps the library's volatile `clock_timestamp()`, which cannot be an index condition.
- Each trial is a fresh process on a truncated table: seed W waiting rows (occurred 2 h ago, next_retry_at +1 day), VACUUM ANALYZE, EXPLAIN (ANALYZE, BUFFERS) the empty claim; add a ready backlog of 20,000 rows, VACUUM ANALYZE, EXPLAIN the claim (LIMIT 100); each EXPLAIN is the median of 5 rolled-back runs.
- Steady drain for 20 s with 2 workers (one connection each, prepared statements, batch 100): claim, then the library's CompleteSql/RetrySql, COMMIT, then insert as many fresh rows, so the backlog never drains. 1.0 % of messages are retried with a 1 h delay (they join the waiting set). No broker: publishing costs nothing, which isolates the database. Read latency = client-side time of the claim statement including reading the rows.
- Starvation: 200 probe rows whose next_retry_at falls 2..10 s into the drain and whose occurred_on_utc lies inside the backlog's span. Latency = processed_on_utc - next_retry_at; unserved = still pending at the end.
- WAL B/msg = WAL insert LSN delta over the drain / dispatched messages; it includes the refill INSERTs, which are identical across arms. CHECKPOINT precedes the drain. Drain HOT % is from pg_stat_user_tables (completions are never HOT: processed_on_utc is in the partial predicate).
- Retry write: the library's RetrySql on 2,000 ready rows in transactions of 100, alone on the server. Pass 1 right after CHECKPOINT on densely seeded pages; pass 2 on the same rows after VACUUM, which gives HOT room. HOT % from pg_stat_get_xact_tuples_hot_updated.
- Interleaving: per repetition, levels in shuffled order and arms shuffled within a level (seed 20261108). 3 processes per arm and level.
- Deviation from the spec (docs/reviews/2026-11-08-research-corpus-vs-code.md section 3): 3 processes per arm instead of 5, and a 20 s drain, to fit the ~15 minute budget. Raise with `--reps 5 --seconds 40` for a confirmatory run.

Cells are min / median / max across processes.

## Claim plan (EXPLAIN ANALYZE, BUFFERS)

| Waiting | Arm | n | Empty claim ms | Empty claim buffers | Empty: rows removed by filter | Claim ms (backlog) | Claim buffers | Index |
|---:|---|---:|---|---|---|---|---|---|
| 0 | coalesce | 3 | 0.035 / 0.038 / 0.041 | 0 / 0 / 0 | 0 / 0 / 0 | 0.083 / 0.084 / 0.084 | 210 / 210 / 210 | IX_e1_retry_key |
| 0 | coalesce+clock_timestamp | 3 | 0.031 / 0.032 / 0.041 | 0 / 0 / 0 | 0 / 0 / 0 | 0.071 / 0.071 / 0.073 | 210 / 210 / 210 | same |
| 0 | current | 3 | 0.041 / 0.046 / 0.057 | 0 / 0 / 0 | 0 / 0 / 0 | 0.065 / 0.067 / 0.067 | 210 / 210 / 210 | IX_outbox_messages_pending |
| 1,000 | coalesce | 3 | 0.035 / 0.036 / 0.043 | 2 / 2 / 2 | 0 / 0 / 0 | 0.081 / 0.087 / 0.088 | 212 / 212 / 212 | IX_e1_retry_key |
| 1,000 | coalesce+clock_timestamp | 3 | 0.099 / 0.105 / 0.107 | 84 / 84 / 84 | 1000 / 1000 / 1000 | 0.071 / 0.072 / 0.081 | 212 / 212 / 212 | same |
| 1,000 | current | 3 | 0.117 / 0.119 / 0.135 | 83 / 83 / 83 | 1000 / 1000 / 1000 | 0.151 / 0.159 / 0.181 | 292 / 292 / 292 | IX_outbox_messages_pending |
| 50,000 | coalesce | 3 | 0.038 / 0.043 / 0.047 | 3 / 3 / 3 | 0 / 0 / 0 | 0.095 / 0.095 / 0.104 | 212 / 212 / 212 | IX_e1_retry_key |
| 50,000 | coalesce+clock_timestamp | 3 | 4.583 / 5.110 / 6.784 | 4151 / 4151 / 4151 | 50000 / 50000 / 50000 | 0.077 / 0.079 / 0.101 | 212 / 212 / 212 | same |
| 50,000 | current | 3 | 5.232 / 6.463 / 6.567 | 4095 / 4095 / 4095 | 50000 / 50000 / 50000 | 4.809 / 5.104 / 5.931 | 4302 / 4302 / 4302 | IX_outbox_messages_pending |
| 200,000 | coalesce | 3 | 0.039 / 0.044 / 0.046 | 3 / 3 / 3 | 0 / 0 / 0 | 0.085 / 0.090 / 0.093 | 213 / 213 / 213 | IX_e1_retry_key |
| 200,000 | coalesce+clock_timestamp | 3 | 27.967 / 29.300 / 37.619 | 16592 / 16592 / 16592 | 200000 / 200000 / 200000 | 0.073 / 0.073 / 0.082 | 213 / 213 / 213 | same |
| 200,000 | current | 3 | 26.681 / 27.706 / 28.773 | 16373 / 16373 / 16373 | 200000 / 200000 / 200000 | 36.018 / 36.287 / 36.909 | 16581 / 16581 / 16581 | IX_outbox_messages_pending |

## Steady drain with waiting rows present

| Waiting | Arm | msg/s | Read p50 ms | Read p99 ms | Sampled claim buffers | WAL B/msg | Drain HOT % | Probes unserved | Probe latency p50 ms | Probe latency max ms |
|---:|---|---|---|---|---|---|---|---|---|---|
| 0 | coalesce | 15346 / 22016 / 26001 | 1.227 / 1.391 / 1.397 | 3.412 / 3.728 / 3.998 | 1830 / 2448 / 2954 | 1842 / 1855 / 1855 | 0.0 / 0.0 / 0.0 | 200 / 200 / 200 of 200 | n/a | n/a |
| 0 | current | 20919 / 24339 / 25489 | 1.428 / 1.562 / 1.760 | 4.434 / 4.912 / 6.053 | 2634 / 3083 / 3234 | 1797 / 1812 / 1847 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 4 / 4 / 5 | 10 / 17 / 30 |
| 1,000 | coalesce | 8160 / 20994 / 25358 | 0.955 / 1.192 / 1.492 | 2.491 / 3.867 / 4.789 | 1074 / 2436 / 2977 | 1834 / 1844 / 1862 | 0.0 / 0.0 / 0.0 | 200 / 200 / 200 of 200 | n/a | n/a |
| 1,000 | current | 13492 / 23112 / 23222 | 1.465 / 1.804 / 1.976 | 3.744 / 4.636 / 5.305 | 1887 / 3032 / 3053 | 1768 / 1806 / 1808 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 4 / 4 / 9 | 12 / 13 / 732 |
| 50,000 | coalesce | 19583 / 23125 / 24923 | 1.282 / 1.363 / 1.519 | 4.039 / 4.501 / 4.533 | 2335 / 2710 / 2936 | 1852 / 1859 / 1876 | 0.0 / 0.0 / 0.0 | 200 / 200 / 200 of 200 | n/a | n/a |
| 50,000 | current | 6573 / 13506 / 14120 | 7.304 / 7.838 / 8.006 | 10.042 / 11.009 / 11.255 | 5027 / 5871 / 5944 | 1774 / 1782 / 1819 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 6 / 6 / 18 | 18 / 28 / 1475 |
| 200,000 | coalesce | 24133 / 24232 / 26437 | 1.215 / 1.411 / 1.607 | 4.556 / 4.556 / 4.590 | 2006 / 2804 / 2833 | 1871 / 1872 / 1881 | 0.0 / 0.0 / 0.0 | 200 / 200 / 200 of 200 | n/a | n/a |
| 200,000 | current | 2524 / 3309 / 3317 | 50.347 / 51.864 / 52.169 | 58.355 / 59.843 / 60.279 | 16938 / 16990 / 16990 | 1992 / 1992 / 2080 | 0.0 / 0.0 / 0.0 | 0 / 0 / 0 of 200 | 38 / 38 / 73 | 3211 / 3531 / 5444 |

## Retry UPDATE alone

| Waiting | Arm | Pass 1 WAL B/row | Pass 1 HOT % | Pass 2 WAL B/row | Pass 2 HOT % |
|---:|---|---|---|---|---|
| 0 | coalesce | 6124 / 6334 / 6528 | 0.0 / 0.0 / 0.0 | 916 / 916 / 917 | 0.0 / 0.0 / 0.0 |
| 0 | current | 5572 / 6296 / 6498 | 0.0 / 0.3 / 1.4 | 897 / 911 / 927 | 1.0 / 2.3 / 4.3 |
| 1,000 | coalesce | 5054 / 6232 / 6511 | 0.0 / 0.0 / 0.0 | 951 / 953 / 955 | 0.0 / 0.0 / 0.0 |
| 1,000 | current | 5377 / 6304 / 6378 | 0.6 / 1.0 / 1.3 | 899 / 901 / 902 | 2.0 / 3.5 / 3.7 |
| 50,000 | coalesce | 6302 / 6516 / 6603 | 0.0 / 0.0 / 0.0 | 953 / 954 / 959 | 0.0 / 0.0 / 0.0 |
| 50,000 | current | 4998 / 5011 / 5958 | 0.3 / 0.7 / 0.9 | 899 / 899 / 916 | 1.9 / 1.9 / 3.0 |
| 200,000 | coalesce | 6741 / 6866 / 6904 | 0.0 / 0.0 / 0.0 | 950 / 954 / 958 | 0.0 / 0.0 / 0.0 |
| 200,000 | current | 4974 / 5067 / 5103 | 0.8 / 0.8 / 1.3 | 898 / 903 / 904 | 1.7 / 1.7 / 2.2 |

## Read latency distribution (all reads of all processes pooled)

Histogram buckets are ms upper bounds, powers of two from 0.125 to 64, then >64. Per-process p99 lists every process, sorted, to show spread and outliers.

| Waiting | Arm | Reads | p50 | p90 | p99 | p99.9 | max | Histogram (<=0.125 .. >64) | Per-process p99 |
|---:|---|---:|---:|---:|---:|---:|---:|---|---|
| 0 | coalesce | 12,678 | 1.347 | 2.441 | 3.778 | 4.835 | 6.034 | 0 0 0 3035 7314 2247 82 0 0 0 0 | 3.41, 3.73, 4.00 |
| 0 | current | 14,155 | 1.555 | 2.938 | 4.988 | 6.786 | 8.911 | 0 0 0 2291 7324 4132 407 1 0 0 0 | 4.43, 4.91, 6.05 |
| 1,000 | coalesce | 10,917 | 1.232 | 2.605 | 4.387 | 5.502 | 6.641 | 0 0 0 3624 5224 1882 187 0 0 0 0 | 2.49, 3.87, 4.79 |
| 1,000 | current | 11,973 | 1.775 | 3.312 | 4.949 | 6.078 | 8.033 | 0 0 0 875 6195 4406 496 1 0 0 0 | 3.74, 4.64, 5.31 |
| 50,000 | coalesce | 13,536 | 1.388 | 2.716 | 4.402 | 5.761 | 7.610 | 0 0 0 3204 7279 2785 268 0 0 0 0 | 4.04, 4.50, 4.53 |
| 50,000 | current | 6,843 | 7.687 | 9.586 | 11.044 | 14.149 | 17.579 | 0 0 0 0 0 0 3884 2953 6 0 0 | 10.04, 11.01, 11.25 |
| 200,000 | coalesce | 14,969 | 1.353 | 3.042 | 4.579 | 5.826 | 7.076 | 0 0 0 3379 7789 3395 406 0 0 0 0 | 4.56, 4.56, 4.59 |
| 200,000 | current | 1,834 | 51.663 | 55.801 | 59.496 | 77.643 | 77.643 | 0 0 0 0 0 0 0 0 10 1817 7 | 58.36, 59.84, 60.28 |

Raw data: `trials.csv` (one row per process), `reads.csv` (every claim), `environment.json`, `plans/*.json` (EXPLAIN JSON of repetition 0).
