# E10: pooled vs lane dispatch connections, end to end

Generated 2026-11-09 14:42 UTC by `dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes`.

## Environment

- cpu: `AMD Ryzen 9 9900X 12-Core Processor`
- logicalCores: `24`
- os: `Microsoft Windows 10.0.26200`
- runtime: `10.0.10`
- npgsql: `10.0.3.0`
- docker: `29.5.3 Docker Desktop ncpu=20 mem=33653682176`
- postgresContainer: `/outbox-comparisons-pg postgres:17-alpine NanoCpus=0 Memory=0`
- gitHead: `4d5934bfe2f135ebca3482e38bf453c6e02c2c7a`
- gitDirtyFiles: `15`
- database: `outbox_e10_lanes`
- arms: `pooled:1,lanes:1,pooled:4,lanes:4`
- armOrder: `shuffled per repetition with one Random(42)`
- postgres: `{"Version":"PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit","Settings":{"autovacuum":"on","checkpoint_timeout":"300s","fsync":"on","full_page_writes":"on","idle_in_transaction_session_timeout":"0ms","idle_session_timeout":"0ms","max_connections":"100","max_wal_size":"1024MB","shared_buffers":"163848kB","synchronous_commit":"on","tcp_keepalives_idle":"7200s","wal_level":"replica"}}`
- outbox options: `{"OutboxProcessorBatchSize":100,"ConcurrentBatches":"per arm","OutboxProcessorMaxParalleism":16,"PublishBatchTimeout":"00:00:30","BatchReadTimeout":"00:00:30","OutboxProcessorFrequencySeconds":5,"RetryPollInterval":"00:00:01","RetryIntervals":"00:00:05 00:00:30 00:02:00 00:10:00 00:30:00"}`

## Method

- Arms: mode {pooled, lanes} x ConcurrentBatches; batch 100, library-default OutboxProcessorMaxParalleism and PublishBatchTimeout. 5 repetitions, every run a fresh process, arm order shuffled per repetition (Random(42)).
- Dispatch has its own data source built with `UseOutboxDispatchSettings(cb, mode)` and a per-process Application Name; the store is the library's `NpgsqlPooledOutboxStore` or `NpgsqlLaneOutboxStore` (lanes = cb + 1) registered through `AddNpgsqlOutboxServices(connections: mode)`, then wrapped in a timing decorator (both arms). Producers use a separate source and the library's Npgsql unit of work.
- Read = `ReadBatchAsync` (acquire + claim) of the fresh lane that returned rows; empty reads (idle polls) and due-lane reads are reported apart. Save and dispose are the returned batch's `SaveAsync` and `DisposeAsync`. Stopwatch timestamps.
- P1 warm drain: 20000 x 512 B seeded, host started, first 2000 receipts discarded; msg/s from the 2000th receipt to the last; CPU ms/msg is whole-process TotalProcessorTime over the messages received meanwhile.
- P2 trickle: open loop at 100 msg/s for 20 s, one unit of work per message; e2e latency from the intended send time to first receipt.
- P3: 45 s with no messages, then a 1000-message burst in one commit; first_read_ms is the first fresh read with rows ending after the commit started.
- P4: `pg_terminate_backend` of every dispatch backend while idle, then a 1000-message burst. P5: `docker restart outbox-comparisons-pg`, wait for a fresh connection, then a 1000-message burst. recovery_s = burst commit (first attempt if a lost reply made it uncertain) to last receipt of a sent id.
- Each phase ends when all its messages arrive or 60 s pass (timed_out); then the harness waits for pending = 0 (pending_wait_timed_out). Only ids this child produced count: lost = sent ids never received after that wait, foreign = received ids of the phase's type it never sent, unmatched_deliveries = unknown type or id; duplicates are repeated ids; retry_sum = sum(retry_count) on the phase's rows. P2 messages not received count as +inf latency (e2e_n = how many arrived). A run lock (advisory lock on the database) keeps a second harness out.
- Cells: median [min-max] over runs. Every row is in runs.csv; dispatch sessions at 1 Hz in timeseries.csv; pg_stat_statements (reset at the start of P1's measured window) in statements.csv; index and TOAST state at run end in relations.csv.

## P1-warm-drain

| metric | lanes:1 (n=5) | pooled:1 (n=5) | lanes:4 (n=5) | pooled:4 (n=5) |
|---|---|---|---|---|
| warmup_discarded | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] |
| msg_per_s | 13,061 [12,244-13,969] | 12,103 [10,406-13,344] | 40,609 [36,859-41,379] | 40,196 [38,067-42,312] |
| drain_s | 1.38 [1.29-1.47] | 1.49 [1.35-1.73] | 0.44 [0.44-0.49] | 0.45 [0.43-0.47] |
| cpu_ms_per_msg | 0.08 [0.07-0.12] | 0.1 [0.08-0.13] | 0.08 [0.07-0.09] | 0.08 [0.06-0.08] |
| sent | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] |
| received_at_end | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 180 [180-180] | 180 [180-180] | 178 [177-178] | 178 [177-178] |
| read_p50_ms | 0.76 [0.72-0.81] | 0.76 [0.74-0.79] | 0.98 [0.97-1.04] | 1.04 [0.99-1.07] |
| read_p99_ms | 1.2 [1.04-1.62] | 1.28 [1.14-1.35] | 2.75 [1.66-7.26] | 1.97 [1.41-2.19] |
| read_max_ms | 1.58 [1.44-6.71] | 1.61 [1.45-1.86] | 7.13 [1.77-7.9] | 2.93 [1.49-3.79] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 1 [1-1] | 1 [1-1] | 3 [2-3] | 2 [1-3] |
| empty_read_p50_ms | 13.09 [12.33-14.79] | 13.18 [12.13-25.87] | 4.02 [1-5.13] | 4.95 [2.08-6.58] |
| save_p50_ms | 1.82 [1.78-1.91] | 1.86 [1.83-1.88] | 2.35 [2.33-2.38] | 2.33 [2.23-2.57] |
| save_p99_ms | 2.79 [2.53-3.44] | 3.1 [2.64-62.71] | 4.17 [3.76-4.19] | 4.33 [3.74-4.94] |
| dispose_p50_ms | 0 [0-0] | 0.01 [0.01-0.01] | 0 [0-0] | 0.01 [0.01-0.01] |
| dispose_p99_ms | 0.01 [0-0.01] | 0.02 [0.01-0.02] | 0.01 [0.01-0.02] | 0.02 [0.02-0.03] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| pending_end | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| retry_sum | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| rows_retried | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dead_lettered | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| store_exceptions | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| log_warnings | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |

## P2-trickle

| metric | lanes:1 (n=5) | pooled:1 (n=5) | lanes:4 (n=5) | pooled:4 (n=5) |
|---|---|---|---|---|
| e2e_n | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] |
| produce_failures | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| schedule_lag_max_ms | 16.15 [15.99-16.65] | 16.25 [15.93-16.43] | 16.26 [15.84-16.45] | 16.26 [15.68-16.3] |
| e2e_p50_ms | 10.33 [10.26-10.48] | 10.23 [9.97-13.14] | 10.33 [10.17-10.37] | 10.17 [10.14-10.25] |
| e2e_p99_ms | 20.33 [20.14-20.44] | 20.38 [19.97-36.75] | 20.38 [20.17-20.5] | 20.17 [20.06-20.43] |
| e2e_max_ms | 31.05 [30.29-31.36] | 30.35 [29.19-55.49] | 30.69 [29.74-31.84] | 30.12 [29.86-34.6] |
| commit_to_receive_p50_ms | 1 [0.98-1.03] | 1.02 [1-1.07] | 1.02 [1.02-1.04] | 1.01 [0.99-1.05] |
| commit_to_receive_p99_ms | 2.82 [2.78-2.92] | 2.95 [2.85-3.39] | 2.94 [2.83-2.96] | 2.91 [2.78-3.15] |
| commit_to_receive_max_ms | 9.08 [7.56-9.5] | 10.75 [3.63-29.13] | 3.85 [3.58-4.03] | 9.47 [4.24-11.2] |
| sent | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] |
| received_at_end | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 1,992 [1,989-1,994] | 1,992 [1,853-1,994] | 1,991 [1,990-1,994] | 1,991 [1,989-1,993] |
| read_p50_ms | 0.44 [0.43-0.45] | 0.46 [0.45-0.46] | 0.47 [0.43-0.47] | 0.46 [0.42-0.46] |
| read_p99_ms | 0.66 [0.59-0.7] | 0.67 [0.65-0.73] | 0.67 [0.65-0.69] | 0.68 [0.63-0.81] |
| read_max_ms | 1.34 [1-6.65] | 1.36 [1.24-8.78] | 1.4 [1.26-3.3] | 1.33 [1.26-8.06] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 32 [30-35] | 32 [30-61] | 33 [30-34] | 33 [31-34] |
| empty_read_p50_ms | 1.04 [0.96-1.07] | 1.01 [0.89-1.09] | 1.12 [1.07-1.16] | 1.1 [1.08-1.2] |
| save_p50_ms | 1.14 [1.13-1.19] | 1.2 [1.16-1.21] | 1.18 [1.17-1.18] | 1.17 [1.16-1.18] |
| save_p99_ms | 1.69 [1.6-1.78] | 1.83 [1.65-21.37] | 1.78 [1.58-1.8] | 1.74 [1.62-1.81] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0.01] | 0.01 [0.01-0.01] | 0 [0-0] | 0.01 [0.01-0.01] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| pending_end | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| retry_sum | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| rows_retried | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dead_lettered | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| store_exceptions | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| log_warnings | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |

## P3-idle-burst

| metric | lanes:1 (n=5) | pooled:1 (n=5) | lanes:4 (n=5) | pooled:4 (n=5) |
|---|---|---|---|---|
| idle_s | 45 [45-45] | 45 [45-45] | 45 [45-45] | 45 [45-45] |
| producer_attempts | 1 [1-1] | 1 [1-1] | 1 [1-1] | 1 [1-1] |
| producer_failed | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_time_uncertain | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_ms | 29.21 [28.51-32.47] | 28.39 [27.38-29.24] | 28.28 [27.45-30.32] | 28.26 [27.76-30.21] |
| first_read_ms | 1.11 [0.75-1.16] | 1.01 [0.98-2.08] | 1 [0.88-1.25] | 1.16 [1.02-1.2] |
| sent | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| received_at_end | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 10 [10-10] | 10 [10-10] | 10 [10-10] | 10 [10-10] |
| read_p50_ms | 0.72 [0.65-0.78] | 0.73 [0.71-0.83] | 1 [0.98-1.08] | 0.98 [0.97-1.06] |
| read_p99_ms | 1.11 [1.03-1.24] | 1.14 [1.01-2.08] | 1.59 [1.45-1.82] | 1.47 [1.38-1.69] |
| read_max_ms | 1.11 [1.03-1.24] | 1.14 [1.01-2.08] | 1.59 [1.45-1.82] | 1.47 [1.38-1.69] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 0 [0-0] | 0 [0-0] | 3 [3-3] | 3 [3-3] |
| empty_read_p50_ms | - | - | 1.08 [0.96-1.18] | 0.94 [0.87-1.16] |
| save_p50_ms | 1.71 [1.53-1.8] | 1.8 [1.68-1.96] | 3.01 [2.48-3.5] | 2.57 [2.2-3.16] |
| save_p99_ms | 1.93 [1.88-2.06] | 2.24 [2.03-3.26] | 4.13 [3.62-4.99] | 4.29 [3.41-4.66] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0] | 0 [0-0.01] | 0.01 [0.01-0.02] | 0 [0-0.01] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_censored | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_anomaly | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_s | 0.07 [0.07-0.08] | 0.07 [0.07-0.08] | 0.03 [0.03-0.04] | 0.03 [0.03-0.04] |
| pending_end | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| retry_sum | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| rows_retried | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dead_lettered | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| store_exceptions | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| log_warnings | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |

## P4-backend-kill

| metric | lanes:1 (n=5) | pooled:1 (n=5) | lanes:4 (n=5) | pooled:4 (n=5) |
|---|---|---|---|---|
| dispatch_backends | 3 [3-3] | 3 [3-3] | 5 [5-5] | 4 [4-4] |
| killed | 3 [3-3] | 3 [3-3] | 5 [5-5] | 4 [4-4] |
| producer_attempts | 1 [1-1] | 1 [1-1] | 1 [1-1] | 1 [1-1] |
| producer_failed | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_time_uncertain | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_ms | 27.07 [26.57-27.31] | 26.18 [24.78-28.1] | 25.9 [25.65-28.29] | 26.25 [25.56-26.79] |
| first_read_ms | 9.03 [2.19-9.29] | 2.01 [1.65-2.12] | 9.74 [9.05-11.97] | 1.81 [1.64-1.98] |
| sent | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| received_at_end | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 10 [10-10] | 10 [10-10] | 10 [10-10] | 10 [10-10] |
| read_p50_ms | 0.72 [0.72-0.75] | 0.78 [0.71-0.81] | 1.06 [0.98-1.1] | 1.08 [0.96-1.18] |
| read_p99_ms | 9.03 [2.19-9.29] | 2.01 [1.65-2.12] | 10.43 [9.57-11.97] | 10.05 [9.85-10.99] |
| read_max_ms | 9.03 [2.19-9.29] | 2.01 [1.65-2.12] | 10.43 [9.57-11.97] | 10.05 [9.85-10.99] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 0 [0-0] | 2 [2-2] | 1 [1-2] | 3 [3-3] |
| empty_read_p50_ms | - | 9.49 [1.36-9.72] | 1.05 [1.01-1.41] | 1.66 [1.21-2.17] |
| save_p50_ms | 1.85 [1.69-2] | 1.95 [1.8-1.98] | 3.15 [2.13-3.41] | 2.62 [2.16-3.34] |
| save_p99_ms | 3.35 [3.31-6.21] | 3.45 [3.04-3.5] | 4.51 [4.36-5.85] | 4.55 [4.47-5.18] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0] | 0 [0-0] | 0 [0-0.01] | 0 [0-0] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_censored | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_anomaly | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_s | 2.1 [2.08-2.12] | 2.09 [2.09-2.1] | 6.07 [6.06-6.08] | 2.05 [2.04-2.06] |
| pending_end | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| retry_sum | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| rows_retried | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dead_lettered | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| store_exceptions | 2 [2-2] | 1 [1-1] | 4 [4-4] | 1 [1-1] |
| log_warnings | 2 [2-2] | 1 [1-1] | 4 [4-4] | 1 [1-1] |

Store exceptions and library warnings:

- rep1-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep1-lanes1: log:Error:LogProcessorTickFailed=2; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep1-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep1-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep2-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep2-lanes1: log:Error:LogProcessorTickFailed=2; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep2-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep2-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep3-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep3-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep3-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep3-lanes1: log:Error:LogProcessorTickFailed=2; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep4-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep4-lanes1: log:Error:LogProcessorTickFailed=2; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep4-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep4-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep5-lanes1: log:Error:LogProcessorTickFailed=2; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep5-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep5-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep5-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1

## P5-restart

| metric | lanes:1 (n=5) | pooled:1 (n=5) | lanes:4 (n=5) | pooled:4 (n=5) |
|---|---|---|---|---|
| dispatch_backends | 1 [1-1] | 2 [1-2] | 4 [4-4] | 4 [4-4] |
| docker_restart_s | 1.14 [1.11-1.15] | 1.14 [1.11-1.17] | 1.13 [1.1-1.17] | 1.14 [1.11-1.16] |
| server_up_s | 1.16 [1.15-1.18] | 1.16 [1.13-1.2] | 1.15 [1.12-1.2] | 1.16 [1.13-1.19] |
| producer_attempts | 2 [2-2] | 2 [2-2] | 2 [2-2] | 2 [2-2] |
| producer_failed | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_time_uncertain | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_ms | 32.38 [31.42-34.18] | 32.22 [31.25-33.61] | 34 [32.61-36.28] | 32.06 [31.61-33.4] |
| first_read_ms | 9.42 [8.32-9.88] | 8.81 [8.36-9.61] | 9.97 [8.66-10.49] | 10.37 [8.46-10.62] |
| sent | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| received_at_end | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 10 [10-10] | 10 [10-10] | 10 [10-11] | 10 [10-10] |
| read_p50_ms | 0.74 [0.69-0.77] | 0.7 [0.67-0.82] | 1.21 [0.99-1.48] | 1.01 [0.93-1.12] |
| read_p99_ms | 9.42 [8.32-9.88] | 8.81 [8.36-9.61] | 10.24 [9.66-10.84] | 10.37 [9.26-10.62] |
| read_max_ms | 9.42 [8.32-9.88] | 8.81 [8.36-9.61] | 10.24 [9.66-10.84] | 10.37 [9.26-10.62] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 0 [0-0] | 0 [0-0] | 2 [1-2] | 2 [0-3] |
| empty_read_p50_ms | - | - | 1.11 [1.05-8.96] | 1.2 [1.15-1.41] |
| save_p50_ms | 1.81 [1.72-1.91] | 1.81 [1.7-2.16] | 3.3 [2.72-3.54] | 2.82 [2.72-2.99] |
| save_p99_ms | 2.98 [2.67-3.7] | 3.06 [2.76-3.77] | 4.54 [3.92-6.45] | 3.82 [3.68-5.33] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0.01] | 0 [0-0.01] | 0 [0-0.01] | 0 [0-0] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_censored | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_anomaly | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_s | 0.08 [0.07-0.08] | 0.08 [0.08-0.08] | 5.62 [5.55-5.65] | 0.67 [0.04-0.67] |
| pending_end | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| retry_sum | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| rows_retried | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dead_lettered | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| store_exceptions | 1 [1-1] | 1 [1-1] | 4 [4-5] | 3 [1-3] |
| log_warnings | 1 [1-1] | 1 [1-1] | 4 [4-4] | 2 [1-2] |

Store exceptions and library warnings:

- rep1-pooled4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep1-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep1-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep1-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep2-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep2-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep2-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep2-pooled4: log:Error:LogProcessorTickFailed=2; oldest-pending:PostgresException 57P01=1; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep3-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep3-pooled4: log:Error:LogProcessorTickFailed=2; oldest-pending:PostgresException 57P01=1; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep3-lanes4: log:Error:LogProcessorTickFailed=4; oldest-pending:NpgsqlException/IOException=1; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep3-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep4-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep4-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep4-pooled4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep4-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep5-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep5-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep5-lanes4: log:Error:LogProcessorTickFailed=4; read-due:PostgresException 57P01=2; read-fresh:PostgresException 57P01=2
- rep5-pooled4: log:Error:LogProcessorTickFailed=2; oldest-pending:PostgresException 57P01=1; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1

## Verdict (decision rule applied mechanically)

Clauses: (1a) P1 msg/s not worse: PASS unless the lanes max is below the pooled min. (1b) P1 read p50 lower with non-overlapping ranges: PASS if lanes max < pooled min, FAIL if lanes min > pooled max, otherwise insufficient; 1a and 1b are insufficient if any P1 run is missing or timed out. Per fault phase: (2a) lanes lose nothing: every lanes run has a result with lost = 0, foreign = 0 and pending_end = 0; (2b) retries: mean retry_sum per lanes run <= the pooled mean; (2c) recovery: lanes median recovery_s <= 2x the pooled median, where a run that never received everything counts as +inf (a lanes one FAILs) and a run complete only after the 60 s window keeps its real time. A lanes run without a result FAILs 2a and 2c. A fault phase that did not run counts as insufficient. Switch only if every clause passes for every ConcurrentBatches value.

| cb | 1a drain msg/s | 1b read p50 | 2a P4 lost | 2b P4 retries | 2c P4 recovery | 2a P5 lost | 2b P5 retries | 2c P5 recovery | verdict |
|---|---|---|---|---|---|---|---|---|---|
| 1 | **PASS** pooled 12,103 [10,406-13,344] vs lanes 13,061 [12,244-13,969] | **insufficient (ranges overlap)** pooled 0.76 [0.74-0.79] vs lanes 0.76 [0.72-0.81] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **PASS** pooled 2.09 [2.09-2.1] vs lanes 2.1 [2.08-2.12] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **PASS** pooled 0.08 [0.08-0.08] vs lanes 0.08 [0.07-0.08] | **keep Pooled** |
| 4 | **PASS** pooled 40,196 [38,067-42,312] vs lanes 40,609 [36,859-41,379] | **insufficient (ranges overlap)** pooled 1.04 [0.99-1.07] vs lanes 0.98 [0.97-1.04] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **FAIL** pooled 2.05 [2.04-2.06] vs lanes 6.07 [6.06-6.08] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **FAIL** pooled 0.67 [0.04-0.67] vs lanes 5.62 [5.55-5.65] | **keep Pooled** |

**Decision: keep Pooled as the default and document Lanes as opt-in.**

## Limits

- One host runs the client, PostgreSQL and RabbitMQ over localhost: no real network latency, so the gain from reusing connections and prepared statements is understated.
- Faults are an RST-style backend termination (`pg_terminate_backend`) and a server restart; a silent firewall drop (no RST, only Keepalive notices) is not simulated.
- 5 runs per arm show spread, not a distribution; the non-overlap test is strict for that reason.
- Windows timer granularity (~15.6 ms) affects sleeps and the trickle schedule (e2e counts from the intended time), not Stopwatch measurements.
- The idle dispatcher still polls (fresh lane every OutboxProcessorFrequencySeconds, retry lane every RetryPollInterval), so held lanes are not idle for the whole P3 window.
- The timing decorator adds one small object per non-empty batch and its timestamps to both arms.
