# E5: sustained churn, default autovacuum vs per-table scale_factor=0 + threshold

## Environment

- utc: 2026-11-08T20:46:49.7677448Z
- cpu: AMD Ryzen 9 9900X 12-Core Processor
- logicalCores: 24
- os: Microsoft Windows 10.0.26200
- runtime: .NET 10.0.10
- docker: NCPU=20 MemTotal=33653682176 Server=29.5.3 OS=Docker Desktop Kernel=6.18.33.1-microsoft-standard-WSL2
- containerLimits: none set (container shares the Docker VM's CPUs and memory)
- gitCommit: c7d4ab70dc38964ea8015c12d2da7b35f80c6cd6
- gitDirtyFiles: 152
- npgsql: 10.0.3.0
- postgres: PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit
- pg settings (first run): autovacuum=on, autovacuum_analyze_scale_factor=0.1, autovacuum_max_workers=3, autovacuum_naptime=15s, autovacuum_vacuum_cost_delay=2ms, autovacuum_vacuum_cost_limit=-1, autovacuum_vacuum_insert_scale_factor=0.2, autovacuum_vacuum_insert_threshold=1000, autovacuum_vacuum_scale_factor=0.2, autovacuum_vacuum_threshold=50, fsync=on, full_page_writes=on, maintenance_work_mem=65536kB, max_wal_size=1024MB, server_version=17.11, shared_buffers=163848kB, synchronous_commit=on
- pgstattuple available: True

## Workload

Fresh `postgres:17-alpine` container per process (fsync, synchronous_commit, full_page_writes on; autovacuum_naptime=15s). Seed 50,000 processed rows (552 B content) spread over a 100 s retention window, VACUUM ANALYZE, CHECKPOINT. Then 20 s of 500 msg/s from 4 fixed-rate producers (10 msg/tx, Array writer), one dispatch loop (batch 100, null publisher, 10 ms poll gap when empty) and the library's cleanup DELETE every 20 s with cutoff now - retention. Arm `tuned`: `ALTER TABLE outbox.outbox_messages SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 10000)`. Arm `default`: no reloptions, trigger at 50 + 0.2 x 50,000 dead tuples. 1 fresh processes per arm, ABBA order. Shortened from the spec's 1-2 h: see the README.

## Per run

| # | arm | proc | msg/s | backlog | autovac | read p50 | p90 | p99 | p99.9 | max | p99 first⅓ | p99 last⅓ | drift | pending idx peak KiB | final KiB | table KiB | n_dead_tup | dead % (exact) | free % | EXPLAIN start ms/bufs | end ms/bufs | p99 per window |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 0 | default | 0 | 499 | 40 | 0 | 0.99 | 1.33 | 1.78 | 4.40 | 71.24 | 2.04 | 1.70 | 0.83 | 16 | 16 | 41856 | 9598 | 1.47 | 9.96 | 0.032/1 | 0.068/47 | ▆█▁▃ |
| 1 | tuned | 0 | 499 | 40 | 0 | 1.03 | 1.35 | 1.70 | 4.58 | 35.60 | 1.54 | 1.68 | 1.09 | 16 | 16 | 41952 | 9640 | 1.46 | 10.18 | 0.025/1 | 0.051/57 | █▁▃▂ |

## Per arm (min / median / max over processes)

| metric | default | tuned |
|---|---|---|
| read p99 ms (whole run) | 1.78 / 1.78 / 1.78 | 1.70 / 1.70 / 1.70 |
| read p99.9 ms | 4.40 / 4.40 / 4.40 | 4.58 / 4.58 / 4.58 |
| p99 drift (median window p99, last⅓ / first⅓) | 0.83 / 0.83 / 0.83 | 1.09 / 1.09 / 1.09 |
| p99 last⅓ ms | 1.70 / 1.70 / 1.70 | 1.68 / 1.68 / 1.68 |
| pending index peak KiB | 16 / 16 / 16 | 16 / 16 / 16 |
| pending index final KiB | 16 / 16 / 16 | 16 / 16 / 16 |
| table final KiB | 41856 / 41856 / 41856 | 41952 / 41952 / 41952 |
| n_dead_tup final | 9598 / 9598 / 9598 | 9640 / 9640 / 9640 |
| dead tuple % (pgstattuple) | 1.47 / 1.47 / 1.47 | 1.46 / 1.46 / 1.46 |
| autovacuums during run | 0 / 0 / 0 | 0 / 0 / 0 |
| EXPLAIN read shared buffers at end | 47 / 47 / 47 | 57 / 57 / 57 |
| achieved msg/s | 499 / 499 / 499 | 499 / 499 / 499 |
| backlog at end | 40 / 40 / 40 | 40 / 40 / 40 |

## Validity checks

- tuned run 1 never autovacuumed: lower --threshold or --naptime, or run longer.

Window p99 sparkline is per run on its own scale (min to max). Raw per-window rows: raw.csv.
