# E6: per-message end-to-end latency, open-loop producer

## Environment

| Item | Value |
|---|---|
| utc | "2026-11-08T20:48:20.2311919+00:00" |
| cpu | AMD Ryzen 9 9900X 12-Core Processor |
| logicalCores | 24 |
| os | Microsoft Windows 10.0.26200 |
| runtime | 10.0.10 |
| serverGc | false |
| concurrentGc | Interactive |
| postgres | PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit |
| pgSettings | {"checkpoint_timeout":"300s","commit_delay":"0","fsync":"on","full_page_writes":"on","max_connections":"100","max_wal_size":"1024MB","shared_buffers":"163848kB","synchronous_commit":"on","wal_level":"replica","wal_sync_method":"fdatasync"} |
| rabbitmq | 4.4.0 |
| docker | 29.5.3 \| Docker Desktop \| NCPU=20 \| MemTotal=33653682176 |
| dockerContainers | outbox-dataaccess-bench-pg postgres:17-alpine 127.0.0.1:5432->5432/tcp<br>outbox-comparisons-rabbit rabbitmq:4-alpine 127.0.0.1:55672->5672/tcp<br>outbox-comparisons-pg postgres:17-alpine 127.0.0.1:55432->5432/tcp<br>tamas-reactive-resume-reactive-resume-1 ghcr.io/reactive-resume/reactive-resume:v6 127.0.0.1:3000->3000/tcp<br>tamas-reactive-resume-postgres-1 postgres:18 5432/tcp |
| dockerContainerLimits |  |
| gitCommit | c7d4ab70dc38964ea8015c12d2da7b35f80c6cd6 |
| gitDirtyFiles | 152 |
| dispatch | {"Writer":"Array","Batch":100,"Parallelism":32,"ConcurrentBatches":4,"Channels":4,"Worker":"OutboxBackgroundService (commit signal \u002B 5 s poll)"} |
| args |  |

Wall time 8.3 min. Measured capacity (median of the capacity processes' receive rate): **5820 msg/s**.

## End-to-end latency, receive minus created (ms)

Each cell is min / median / max across fresh processes. Open-loop `created` is the scheduled send time; closed-loop `created` is when the message was added to its transaction.

| Arm | n | offered msg/s | received msg/s | p50 | p99 | p99.9 | max | invalid runs |
|---|---|---|---|---|---|---|---|---|
| capacity | 3 | 3912 / 10716 / 11277 | 2475 / 5820 / 6070 | 4055.01 / 6537.54 / 7170.57 | 7002.98 / 8771.19 / 8870.00 | 7059.95 / 8832.36 / 8918.84 | 7063.94 / 8834.28 / 8922.10 | 0 |
| open-50 | 3 | 2910 / 2910 / 2910 | 2910 / 2910 / 2910 | 5.03 / 5.59 / 24.98 | 8.00 / 99.85 / 263.62 | 17.99 / 140.83 / 405.04 | 32.75 / 152.97 / 423.06 | 0 |
| open-110 | 3 | 6402 / 6402 / 6402 | 6025 / 6401 / 6402 | 9.28 / 9.99 / 10.26 | 18.20 / 25.72 / 1941.57 | 24.28 / 34.17 / 1984.52 | 31.16 / 39.82 / 1994.89 | 0 |
| closed-group | 3 | 8823 / 12523 / 12907 | 8819 / 12522 / 12904 | 11.13 / 12.35 / 12.53 | 30.91 / 32.94 / 52.29 | 44.43 / 44.61 / 146.74 | 60.32 / 78.25 / 1539.15 | 0 |
| open-90 | 3 | 5238 / 5238 / 5238 | 5017 / 5238 / 5244 | 6.47 / 21.18 / 21.62 | 10.78 / 591.11 / 1352.76 | 26.49 / 611.27 / 1388.58 | 38.46 / 619.85 / 1399.95 | 0 |

## Coordinated omission and stage split (median across processes, ms)

`from txn start` drops the time a message waited for a producer slot, which is what a closed-loop measurement sees. `commit` is created to commit returned; `dispatch` is commit returned to receipt.

| Arm | e2e p99 | from txn start p99 | e2e p99.9 | from txn start p99.9 | commit p99 | dispatch p50 | dispatch p99 | scheduler max lag | drain s |
|---|---|---|---|---|---|---|---|---|---|
| open-50 | 99.85 | 69.51 | 140.83 | 107.11 | 64.34 | 3.12 | 55.93 | 6.61 | 0.0 |
| open-110 | 25.72 | 25.63 | 34.17 | 34.12 | 6.35 | 6.75 | 20.95 | 5.64 | 0.0 |
| closed-group | 32.94 | 32.94 | 44.61 | 44.61 | 6.68 | 7.51 | 28.65 | 0.00 | 0.0 |
| open-90 | 591.11 | 316.92 | 611.27 | 326.67 | 301.39 | 9.23 | 307.28 | 5.21 | 0.0 |

## Closed-loop group latency (the current Tuning metric: 4 x 100-message transactions through all 400 receipts, ms)

| p50 | p99 | max |
|---|---|---|
| 28.63 / 30.19 / 43.66 | 51.00 / 53.92 / 83.71 | 64.38 / 91.82 / 1573.52 |

## Distribution shape (pooled across processes, % of messages per e2e bucket, upper edge in ms)

| Arm | ≤0.5 | ≤1 | ≤2 | ≤4 | ≤8 | ≤16 | ≤32 | ≤64 | ≤128 | ≤256 | ≤512 | ≤1024 | ≤2048 | ≤4096 | ≤8192 | ≤16384 | >16384 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| capacity |  |  |  |  |  |  |  |  |  |  |  |  | 8.8 | 17.8 | 64.8 | 8.7 |  |
| open-50 |  |  |  | 10.4 | 59.6 | 5.7 | 9.2 | 12.1 | 2.4 | 0.3 | 0.3 |  |  |  |  |  |  |
| open-110 |  |  |  | 0.0 | 20.9 | 68.1 | 3.7 | 1.5 | 1.7 | 0.8 | 0.7 |  | 2.6 |  |  |  |  |
| closed-group |  |  |  |  | 10.4 | 73.9 | 12.2 | 3.4 | 0.1 | 0.0 |  |  | 0.0 |  |  |  |  |
| open-90 |  |  |  | 0.1 | 40.8 | 20.3 | 16.8 | 10.5 | 1.7 | 2.3 | 2.2 | 1.6 | 3.6 |  |  |  |  |

## Every process, in run order

| # | Arm | round | target | offered | received | p50 | p99 | p99.9 | max | measured | missing | dup | failures |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 1 | capacity | 1 | 0 | 3912 | 2475 | 7170.57 | 8771.19 | 8832.36 | 8834.28 | 58682 | 0 | 0 | 0 |
| 2 | capacity | 2 | 0 | 10716 | 5820 | 4055.01 | 7002.98 | 7059.95 | 7063.94 | 160742 | 0 | 0 | 0 |
| 3 | capacity | 3 | 0 | 11277 | 6070 | 6537.54 | 8870.00 | 8918.84 | 8922.10 | 169156 | 0 | 0 | 0 |
| 4 | open-50 | 1 | 2910 | 2910 | 2910 | 5.03 | 8.00 | 17.99 | 32.75 | 87300 | 0 | 0 | 0 |
| 5 | open-110 | 1 | 6402 | 6402 | 6025 | 9.28 | 1941.57 | 1984.52 | 1994.89 | 192060 | 0 | 0 | 0 |
| 6 | closed-group | 1 | 0 | 8823 | 8819 | 12.53 | 52.29 | 146.74 | 1539.15 | 264700 | 0 | 0 | 0 |
| 7 | open-90 | 1 | 5238 | 5238 | 5238 | 6.47 | 10.78 | 26.49 | 38.46 | 157140 | 0 | 0 | 0 |
| 8 | open-110 | 2 | 6402 | 6402 | 6402 | 10.26 | 25.72 | 34.17 | 39.82 | 192060 | 0 | 0 | 0 |
| 9 | open-90 | 2 | 5238 | 5238 | 5017 | 21.62 | 1352.76 | 1388.58 | 1399.95 | 157140 | 0 | 0 | 0 |
| 10 | open-50 | 2 | 2910 | 2910 | 2910 | 24.98 | 99.85 | 140.83 | 152.97 | 87300 | 0 | 0 | 0 |
| 11 | closed-group | 2 | 0 | 12523 | 12522 | 12.35 | 30.91 | 44.61 | 60.32 | 375700 | 0 | 0 | 0 |
| 12 | open-110 | 3 | 6402 | 6402 | 6401 | 9.99 | 18.20 | 24.28 | 31.16 | 192060 | 0 | 0 | 0 |
| 13 | open-50 | 3 | 2910 | 2910 | 2910 | 5.59 | 263.62 | 405.04 | 423.06 | 87300 | 0 | 0 | 0 |
| 14 | open-90 | 3 | 5238 | 5238 | 5244 | 21.18 | 591.11 | 611.27 | 619.85 | 157140 | 0 | 0 | 0 |
| 15 | closed-group | 3 | 0 | 12907 | 12904 | 11.13 | 32.94 | 44.43 | 78.25 | 387200 | 0 | 0 | 0 |

Raw per-message CSVs (`raw/*.csv`: seq, created/started/committed/received in µs from the measurement start, e2e ms) and per-process summaries (`raw/*.json`) sit next to this file.
