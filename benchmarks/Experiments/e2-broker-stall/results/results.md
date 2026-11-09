# E2: row lock while the broker stalls

Generated 2026-11-08 20:24 UTC by `dotnet run -c Release --project benchmarks/Experiments/e2-broker-stall`.

## Environment

- cpu: `AMD Ryzen 9 9900X 12-Core Processor`
- logicalCores: `24`
- os: `Microsoft Windows 10.0.26200`
- docker: `20 CPUs, 33653682176 bytes, Docker Desktop, server 29.5.3`
- postgresContainer: `/outbox-comparisons-pg postgres:17-alpine NanoCpus=0 Memory=0 ShmSize=67108864`
- rabbitContainer: `/jolly_elion rabbitmq:4-alpine NanoCpus=0 Memory=0`
- postgresVersion: `PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit`
- postgresSettings: `{ "autovacuum" : "on", "autovacuum_naptime" : "60s", "autovacuum_vacuum_scale_factor" : "0.2", "autovacuum_vacuum_threshold" : "50", "default_transaction_isolation" : "read committed", "fsync" : "on", "full_page_writes" : "on", "hot_standby_feedback" : "off", "idle_in_transaction_session_timeout" : "0ms", "max_connections" : "100", "shared_buffers" : "163848kB", "synchronous_commit" : "on", "wal_level" : "replica" }`
- gitHead: `c7d4ab70dc38964ea8015c12d2da7b35f80c6cd6`
- gitDirtyFiles: `152`
- outboxOptions: `OutboxProcessorBatchSize 100, OutboxProcessorMaxParalleism 4, PublishBatchTimeout 30 s, BatchReadTimeout 30 s, poll 5 s, other defaults; dispatch shares the producer data source (library default registration)`
- rabbitClient: `ConnectionFactory defaults: RequestedHeartbeat 60 s, AutomaticRecoveryEnabled true, NetworkRecoveryInterval 5 s`

## Method

- Fixed-rate open-loop producers at 200 tx/s; each transaction updates one of 200 rows in `e2.accounts` and inserts one 512-char JSON outbox message through the library's Npgsql unit of work, sharing a 10-connection pool with dispatch.
- The real `OutboxBackgroundService` dispatches through `RabbitMqOutboxPublisher` (confirms, 4 channels). A consumer on its own connection inserts each delivery into `outbox.inbox_messages` and acks.
- Timeline per run: 3 s warm-up (discarded), 7 s pre, then `docker pause` of a private RabbitMQ container for the stall (baseline: a 10 s window with no pause), then 10 s + window/3 recovery.
- 1 Hz samples of pg_stat_activity and pg_stat_user_tables. Every 5 s the harness deletes inbox rows older than 5 s and VACUUMs the three tables (stand-in for autovacuum, whose default naptime outlasts a run), so n_dead_tup shows what VACUUM could not remove.
- 3 fresh processes per arm, arm order shuffled per repetition (seed 42). Cells: median [min-max] over runs; every run is in `runs.csv`, the 1 Hz shape in `timeseries.csv`.
- Commit latency counts from the intended start (no coordinated omission); Windows timer granularity (~15.6 ms) adds up to that much to it. Service latency counts from the actual start. Pool wait is the unit-of-work checkout (Npgsql defers BEGIN).

## Vacuum horizon and dead tuples (max over the measured window)

| arm | n | age(backend_xmin) | age(backend_xid) | idle in tx max s | n_dead_tup outbox | n_dead_tup inbox | n_dead_tup business | business at end | lock waiters |
|---|---|---|---|---|---|---|---|---|---|
| cb1-baseline | 3/3 | 6 [6-6] | 4 [3-7] | 0 [0-0] | 1,014 [1,012-1,017] | 1,998 [999-2,004] | 128 [110-150] | 78 [22-100] | 0 [0-0] |
| cb1-stall10 | 3/3 | 1,995 [1,986-1,999] | 1,995 [1,985-1,996] | 9.94 [9.92-9.95] | 2,727 [2,688-2,878] | 2,006 [1,024-2,014] | 1,957 [1,954-2,009] | 365 [262-390] | 0 [0-1] |
| cb1-stall60 | 3/3 | 5,994 [5,991-5,996] | 5,993 [5,988-5,993] | 29.93 [29.93-29.94] | 12,804 [12,788-12,899] | 3,752 [3,672-3,859] | 5,989 [5,988-6,009] | 580 [558-675] | 0 [0-1] |
| cb4-baseline | 3/3 | 6 [5-6] | 3 [3-4] | 0 [0-0.01] | 816 [815-1,023] | 1,998 [1,002-1,998] | 153 [105-171] | 59 [37-81] | 0 [0-0] |
| cb4-stall10 | 3/3 | 1,993 [1,991-1,996] | 1,989 [1,988-1,990] | 9.93 [9.92-9.94] | 2,686 [2,672-2,690] | 1,012 [1,008-2,986] | 1,991 [1,990-2,018] | 326 [326-403] | 0 [0-1] |
| cb4-stall60 | 3/3 | 5,995 [5,994-5,997] | 5,994 [5,992-5,996] | 29.95 [29.94-29.95] | 12,877 [8,251-12,893] | 3,813 [3,700-3,814] | 5,990 [5,989-5,992] | 646 [356-710] | 0 [0-0] |

## Producer and read latency (ms)

| arm | n | commit p99 pre | commit p99 stall/window | commit max stall/window | commit p99 post | service p99 | pool wait p99 stall | pool wait max | business read p99 stall | business read p99 post | claim read p99 post | dispatch tx max |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| cb1-baseline | 3/3 | 23.23 [23.18-38.99] | 23.37 [23.24-40.53] | 26.22 [24.59-51.42] | 23.31 [23.25-40.76] | 3.65 [3.54-26.19] | 0.01 [0.01-0.01] | 0.1 [0.06-0.16] | 1.01 [0.99-1.12] | 1.08 [0.99-1.12] | 0.92 [0.87-1] | 11.77 [7.78-30.72] |
| cb1-stall10 | 3/3 | 41.62 [22.78-74.05] | 64.33 [23.85-126] | 75.2 [25.15-188] | 69.89 [23.46-73.2] | 54.24 [3.95-63.16] | 4.68 [0.01-65.27] | 21.62 [0.03-137] | 1.14 [1.1-1.16] | 1.07 [1.04-1.19] | 1.53 [1.13-1.6] | 9,997 [9,968-10,004] |
| cb1-stall60 | 3/3 | 23.43 [23.32-38.07] | 24.01 [23.95-76.42] | 31.98 [31.53-92.58] | 23.37 [23.36-48.94] | 28.34 [4.28-59.01] | 0.01 [0.01-16.48] | 4.57 [0.88-40.69] | 1.2 [1.11-1.29] | 1.03 [0.98-1.14] | 1.19 [1.13-1.28] | 30,022 [30,018-30,026] |
| cb4-baseline | 3/3 | 23.46 [23.45-23.51] | 23.12 [22.95-23.27] | 25.19 [24.26-26.19] | 23.32 [23.27-23.38] | 3.83 [3.79-3.93] | 0.01 [0.01-0.01] | 0.1 [0.07-3.08] | 1.06 [1.04-1.11] | 1.02 [1-1.11] | 1.02 [0.92-1.04] | 10.35 [7.28-11.98] |
| cb4-stall10 | 3/3 | 35.25 [23.53-71.16] | 45.98 [23.85-55.7] | 58.65 [25.23-77.04] | 23.31 [23.27-39.16] | 27.11 [4.15-50.43] | 0.01 [0.01-0.31] | 6.77 [0.39-18.44] | 1.12 [1.12-1.18] | 1.09 [1.06-1.11] | 1.3 [1.23-1.39] | 9,994 [9,983-10,002] |
| cb4-stall60 | 3/3 | 23.4 [23.02-23.42] | 23.85 [23.75-24.01] | 28.19 [25.69-32.21] | 24.81 [23.38-42.52] | 5.49 [4.38-23.79] | 0.01 [0.01-0.01] | 2.95 [0.99-3.16] | 1.16 [1.14-1.21] | 1.05 [1.02-1.07] | 1.45 [1.28-1.52] | 30,014 [30,012-30,015] |

## Recovery and correctness

| arm | n | recovery s | pause s | pending max | pending end | produced | received | producer failures | shed | duplicates | retries charged | outages |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| cb1-baseline | 3/3 | - | - | 4 [3-7] | 0 [0-2] | 6,000 [6,000-6,000] | 6,003 [6,002-6,005] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| cb1-stall10 | 3/3 | 1.82 [0.82-1.84] | 9.97 [9.97-9.99] | 1,987 [1,984-1,989] | 0 [0-0] | 6,000 [6,000-6,000] | 6,003 [5,300-6,004] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| cb1-stall60 | 3/3 | 4.82 [4.82-4.84] | 59.98 [59.97-60] | 11,990 [11,989-11,993] | 0 [0-0] | 19,400 [19,400-19,400] | 19,406 [17,607-19,406] | 0 [0-0] | 0 [0-0] | 1 [1-2] | 0 [0-0] | 1 [1-1] |
| cb4-baseline | 3/3 | - | - | 4 [4-4] | 0 [0-0] | 6,000 [6,000-6,000] | 6,005 [6,004-6,005] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| cb4-stall10 | 3/3 | 0.83 [0.82-0.84] | 9.98 [9.97-9.99] | 1,990 [1,990-1,996] | 0 [0-0] | 6,000 [6,000-6,000] | 6,005 [6,004-6,015] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| cb4-stall60 | 3/3 | 1.82 [1.82-1.83] | 59.99 [59.98-59.99] | 11,990 [11,988-11,992] | 0 [0-0] | 19,400 [19,400-19,400] | 19,406 [19,406-19,406] | 0 [0-0] | 0 [0-0] | 1 [1-1] | 0 [0-0] | 1 [1-1] |

## Limits

- One host runs client, PostgreSQL and RabbitMQ. Three runs per arm show spread, not a distribution; read the 1 Hz series for shape.
- Shortened from the spec to fit about 15-18 minutes: 3 processes per arm instead of 5, the 300 s stall omitted (`--stalls 10,60,300` adds it, about +20 min), short pre/post windows.
- The baseline window is 10 s, so cb*-stall60 rows compare against a shorter clean run; compare rates and maxima, not totals.
- The RabbitMQ container is shared across runs (each run uses a fresh queue); the client's 60 s heartbeat can close connections during the 60 s pause.
