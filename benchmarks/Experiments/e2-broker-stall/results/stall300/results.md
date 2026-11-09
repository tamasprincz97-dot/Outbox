# E2: row lock while the broker stalls

Generated 2026-11-09 11:17 UTC by `dotnet run -c Release --project benchmarks/Experiments/e2-broker-stall`.

## Environment

- cpu: `AMD Ryzen 9 9900X 12-Core Processor`
- logicalCores: `24`
- os: `Microsoft Windows 10.0.26200`
- docker: `20 CPUs, 33653682176 bytes, Docker Desktop, server 29.5.3`
- postgresContainer: `/outbox-comparisons-pg postgres:17-alpine NanoCpus=0 Memory=0 ShmSize=67108864`
- rabbitContainer: `/eloquent_murdock rabbitmq:4-alpine NanoCpus=0 Memory=0`
- postgresVersion: `PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit`
- postgresSettings: `{ "autovacuum" : "on", "autovacuum_naptime" : "60s", "autovacuum_vacuum_scale_factor" : "0.2", "autovacuum_vacuum_threshold" : "50", "default_transaction_isolation" : "read committed", "fsync" : "on", "full_page_writes" : "on", "hot_standby_feedback" : "off", "idle_in_transaction_session_timeout" : "0ms", "max_connections" : "100", "shared_buffers" : "163848kB", "synchronous_commit" : "on", "wal_level" : "replica" }`
- gitHead: `c71dfec0f607ee79469213512cdc304182689749`
- gitDirtyFiles: `14`
- outboxOptions: `OutboxProcessorBatchSize 100, OutboxProcessorMaxParalleism 4, PublishBatchTimeout 30 s, BatchReadTimeout 30 s, poll 5 s, other defaults; dispatch shares the producer data source (library default registration)`
- rabbitClient: `ConnectionFactory defaults: RequestedHeartbeat 60 s, AutomaticRecoveryEnabled true, NetworkRecoveryInterval 5 s`

## Method

- Fixed-rate open-loop producers at 200 tx/s; each transaction updates one of 200 rows in `e2.accounts` and inserts one 512-char JSON outbox message through the library's Npgsql unit of work, sharing a 10-connection pool with dispatch.
- The real `OutboxBackgroundService` dispatches through `RabbitMqOutboxPublisher` (confirms, 4 channels). A consumer on its own connection inserts each delivery into `outbox.inbox_messages` and acks.
- Timeline per run: 3 s warm-up (discarded), 7 s pre, then `docker pause` of a private RabbitMQ container for the stall (baseline: a 10 s window with no pause), then 10 s + window/3 recovery.
- 1 Hz samples of pg_stat_activity and pg_stat_user_tables. Every 5 s the harness deletes inbox rows older than 5 s and VACUUMs the three tables (stand-in for autovacuum, whose default naptime outlasts a run), so n_dead_tup shows what VACUUM could not remove.
- 5 fresh processes per arm, arm order shuffled per repetition (seed 42). Cells: median [min-max] over runs; every run is in `runs.csv`, the 1 Hz shape in `timeseries.csv`.
- Commit latency counts from the intended start (no coordinated omission); Windows timer granularity (~15.6 ms) adds up to that much to it. Service latency counts from the actual start. Pool wait is the unit-of-work checkout (Npgsql defers BEGIN).

## Vacuum horizon and dead tuples (max over the measured window)

| arm | n | age(backend_xmin) | age(backend_xid) | idle in tx max s | n_dead_tup outbox | n_dead_tup inbox | n_dead_tup business | business at end | lock waiters |
|---|---|---|---|---|---|---|---|---|---|
| cb1-baseline | 5/5 | 5 [4-6] | 3 [3-7] | 0 [0-0] | 818 [812-1,018] | 1,996 [1,001-2,008] | 122 [105-140] | 57 [42-88] | 0 [0-0] |
| cb1-stall300 | 5/5 | 5,995 [5,993-5,997] | 5,995 [5,991-5,996] | 29.95 [29.94-29.96] | 16,112 [15,800-16,300] | 7,648 [7,566-7,698] | 6,000 [5,994-6,002] | 605 [398-712] | 0 [0-1] |
| cb4-baseline | 5/5 | 6 [5-6] | 5 [3-9] | 0 [0-0] | 1,017 [815-1,019] | 1,998 [1,001-2,000] | 131 [124-138] | 55 [16-96] | 0 [0-1] |
| cb4-stall300 | 5/5 | 5,994 [5,991-5,997] | 5,993 [5,991-5,994] | 29.95 [29.94-29.96] | 33,900 [31,800-35,400] | 3,884 [3,868-3,957] | 5,997 [5,992-6,002] | 673 [268-808] | 1 [0-1] |

## Producer and read latency (ms)

| arm | n | commit p99 pre | commit p99 stall/window | commit max stall/window | commit p99 post | service p99 | pool wait p99 stall | pool wait max | business read p99 stall | business read p99 post | claim read p99 post | dispatch tx max |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| cb1-baseline | 5/5 | 23.24 [23.21-35.52] | 23.27 [23.12-36.41] | 25.44 [24.35-51.91] | 23.3 [23.19-38.86] | 3.64 [3.47-24.28] | 0.01 [0.01-0.01] | 0.04 [0.02-1.22] | 1.02 [1-1.08] | 1.03 [0.99-1.12] | 1.05 [0.97-1.09] | 7.45 [5.89-48.69] |
| cb1-stall300 | 5/5 | 23.38 [23.1-23.46] | 23.79 [23.76-55.49] | 38.38 [30-184] | 23.34 [23.23-38.41] | 4.56 [3.82-39.47] | 0.01 [0.01-0.01] | 5.98 [5.51-131] | 1.11 [1.09-1.11] | 0.95 [0.93-0.96] | 1.19 [1.15-1.24] | 30,020 [30,016-30,031] |
| cb4-baseline | 5/5 | 25.82 [23.11-36.16] | 35.2 [23.21-36.5] | 45.68 [24.63-48.03] | 34.29 [23.24-36.29] | 21.92 [3.51-24.31] | 0.01 [0.01-0.01] | 1.35 [0.04-3.63] | 1.06 [0.99-1.07] | 1.01 [0.99-1.09] | 1.08 [0.99-1.16] | 28.57 [6.5-46.06] |
| cb4-stall300 | 5/5 | 23.33 [23.28-35.66] | 54.81 [23.77-56.61] | 92.18 [32.28-181] | 23.25 [23.13-23.31] | 38.39 [3.81-40.22] | 0.01 [0.01-0.02] | 37.33 [5.64-130] | 1.1 [1.08-1.12] | 0.98 [0.96-1] | 1.47 [1.41-1.49] | 30,024 [30,020-30,026] |

## Recovery and correctness

| arm | n | recovery s | pause s | pending max | pending end | produced | received | producer failures | shed | duplicates | retries charged | outages |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| cb1-baseline | 5/5 | - | - | 4 [3-6] | 0 [0-0] | 6,000 [6,000-6,000] | 6,005 [6,004-6,007] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| cb1-stall300 | 5/5 | 22.84 [21.83-23.83] | 300 [300-300] | 60,192 [60,192-60,194] | 0 [0-0] | 70,400 [70,400-70,400] | 34,993 [32,903-35,051] | 0 [0-0] | 0 [0-0] | 21 [21-22] | 0 [0-0] | 8 [8-8] |
| cb4-baseline | 5/5 | - | - | 4 [4-7] | 0 [0-0] | 6,000 [6,000-6,000] | 6,005 [6,004-6,007] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| cb4-stall300 | 5/5 | 6.84 [6.83-7.83] | 300 [300-300] | 60,191 [60,191-60,194] | 0 [0-0] | 70,400 [70,400-70,400] | 34,985 [34,783-35,303] | 0 [0-0] | 0 [0-0] | 21 [21-23] | 0 [0-0] | 8 [8-8] |

## Budget

- **Horizon:** age(backend_xmin) max <= 7,500 xids: one PublishBatchTimeout (30 s at 200 xid/s) plus 25%. With the stopgap's 5 s timeout the same rule gives 1,250.
- **Dead tuples bounded:** for stalls of at least 90 s, the n_dead_tup max over the last 30 s of the stall is at most 1.25x the max over the 30 s after the first timeout, for the business table and the outbox (outbox floor 100).
- **Producers:** commit p99 in the stall window <= 3x the median window p99 of the baseline with the same ConcurrentBatches.
- A line passes only when every run meets it; cells show runs passing / runs.

| arm | xmin age max | horizon | dead business early -> late | dead outbox early -> late | bounded | commit p99 stall (limit) | producers | verdict |
|---|---|---|---|---|---|---|---|---|
| cb1-baseline | 5 [4-6] | PASS 5/5 | - | - | n/a | 23.27 [23.12-36.41] (69.8) | n/a | **PASS** |
| cb1-stall300 | 5,995 [5,993-5,997] | PASS 5/5 | 5,991 [5,988-5,992] -> 696 [600-879] | 21 [14-31] -> 0 [0-0] | PASS 5/5 | 23.79 [23.76-55.49] (69.8) | PASS 5/5 | **PASS** |
| cb4-baseline | 6 [5-6] | PASS 5/5 | - | - | n/a | 35.2 [23.21-36.5] (106) | n/a | **PASS** |
| cb4-stall300 | 5,994 [5,991-5,997] | PASS 5/5 | 5,990 [5,988-5,992] -> 763 [398-823] | 16 [15-20] -> 0 [0-0] | PASS 5/5 | 54.81 [23.77-56.61] (106) | PASS 5/5 | **PASS** |

## Limits

- One host runs client, PostgreSQL and RabbitMQ. 5 runs per arm show spread, not a distribution; read the 1 Hz series for shape.
- Stalls in this run: 300 s; recovery window after a stall: 45 s; short pre windows.
- The baseline window is 10 s, so stall rows compare against a shorter clean run; compare rates and maxima, not totals.
- The RabbitMQ container is shared across runs (each run uses a fresh queue); the client's 60 s heartbeat can close connections during pauses of 60 s or more.
- `received` under-counts when the queue is deleted before the consumer catches up; no budget line depends on it.
