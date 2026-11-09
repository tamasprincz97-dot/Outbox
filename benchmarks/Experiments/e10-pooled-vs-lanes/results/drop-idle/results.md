# E10: pooled vs lane dispatch connections, end to end

Generated 2026-11-09 16:31 UTC by `dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes`.

## Environment

- cpu: `AMD Ryzen 9 9900X 12-Core Processor`
- logicalCores: `24`
- os: `Microsoft Windows 10.0.26200`
- runtime: `10.0.10`
- npgsql: `10.0.3.0`
- docker: `29.5.3 Docker Desktop ncpu=20 mem=33653682176`
- postgresContainer: `/outbox-comparisons-pg postgres:17-alpine NanoCpus=0 Memory=0`
- gitHead: `76cf78aa36469414f4a47e6694e0b75f9b05301f`
- gitDirtyFiles: `18`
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
| msg_per_s | 12,653 [12,033-13,144] | 12,167 [11,696-12,762] | 37,648 [34,870-38,975] | 38,505 [30,486-39,415] |
| drain_s | 1.42 [1.37-1.5] | 1.48 [1.41-1.54] | 0.48 [0.46-0.52] | 0.47 [0.46-0.59] |
| cpu_ms_per_msg | 0.1 [0.08-0.11] | 0.09 [0.07-0.1] | 0.08 [0.07-0.09] | 0.08 [0.05-0.11] |
| sent | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] |
| received_at_end | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] | 20,000 [20,000-20,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 180 [180-180] | 180 [180-180] | 177 [177-178] | 178 [177-180] |
| read_p50_ms | 0.78 [0.75-0.81] | 0.82 [0.8-0.87] | 1.09 [1.05-1.11] | 1.06 [0.98-1.16] |
| read_p99_ms | 1.29 [1.03-1.39] | 1.48 [1.09-1.83] | 2.32 [1.44-8.79] | 2.24 [1.91-3.98] |
| read_max_ms | 1.55 [1.45-1.78] | 1.81 [1.62-3.63] | 4.04 [1.94-8.8] | 7.43 [2-8.11] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 1 [1-1] | 1 [1-1] | 2 [0-3] | 3 [0-3] |
| empty_read_p50_ms | 12.82 [12.1-14.13] | 14.18 [13-15.33] | 5.34 [4.43-6.2] | 4.06 [3.17-4.66] |
| save_p50_ms | 1.9 [1.88-1.95] | 2.03 [1.92-2.15] | 2.56 [2.42-2.93] | 2.54 [2.37-5.48] |
| save_p99_ms | 3.15 [2.65-3.56] | 2.88 [2.62-3.06] | 4.95 [4.18-7.19] | 5.74 [4.17-9.44] |
| dispose_p50_ms | 0 [0-0] | 0.01 [0.01-0.01] | 0 [0-0] | 0.01 [0.01-0.01] |
| dispose_p99_ms | 0.01 [0.01-0.01] | 0.02 [0.02-0.02] | 0.01 [0.01-0.02] | 0.02 [0.01-0.03] |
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
| schedule_lag_max_ms | 16.31 [15.88-16.49] | 16.01 [15.93-16.39] | 16.01 [15.76-16.43] | 16.04 [15.93-16.62] |
| e2e_p50_ms | 10.3 [9.93-10.36] | 10.12 [10.03-10.3] | 10.32 [10.25-10.46] | 9.99 [9.77-10.34] |
| e2e_p99_ms | 20.39 [20.13-20.48] | 20.63 [20.23-21.12] | 20.4 [20.25-20.75] | 20.5 [20.21-20.93] |
| e2e_max_ms | 31.45 [29.12-32.82] | 32.69 [30.78-33.98] | 32.35 [30.3-48.37] | 33 [30.54-37.17] |
| commit_to_receive_p50_ms | 1.07 [1-1.11] | 1.21 [1.07-1.29] | 1.24 [1.08-1.34] | 1.11 [1.02-1.31] |
| commit_to_receive_p99_ms | 3.09 [2.93-3.55] | 3.47 [3.03-3.75] | 3.38 [3.03-3.73] | 3.13 [3.04-3.54] |
| commit_to_receive_max_ms | 9.99 [3.47-11.39] | 5.92 [4.14-10.11] | 7.2 [4.25-8.15] | 5.01 [4.26-10.17] |
| sent | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] |
| received_at_end | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] | 2,000 [2,000-2,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 1,991 [1,988-1,995] | 1,987 [1,982-1,993] | 1,979 [1,975-1,988] | 1,990 [1,988-1,995] |
| read_p50_ms | 0.46 [0.45-0.47] | 0.5 [0.46-0.51] | 0.49 [0.47-0.56] | 0.48 [0.44-0.53] |
| read_p99_ms | 0.72 [0.64-0.8] | 0.87 [0.67-0.99] | 0.96 [0.71-0.98] | 0.74 [0.69-0.88] |
| read_max_ms | 2.35 [1.26-7.79] | 2.98 [1.26-7.94] | 1.66 [1.34-5.87] | 1.18 [1.02-1.41] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 33 [29-36] | 36 [30-41] | 41 [35-48] | 32 [26-33] |
| empty_read_p50_ms | 1.05 [0.92-1.12] | 1.01 [0.99-1.06] | 0.99 [0.97-1.13] | 1.1 [1.08-1.17] |
| save_p50_ms | 1.17 [1.16-1.2] | 1.23 [1.17-1.26] | 1.2 [1.17-1.28] | 1.19 [1.18-1.24] |
| save_p99_ms | 1.8 [1.71-1.84] | 1.91 [1.79-2.32] | 1.86 [1.81-2.15] | 1.87 [1.8-1.95] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0.01] | 0.01 [0.01-0.01] | 0 [0-0.01] | 0.01 [0.01-0.01] |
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
| commit_ms | 28.46 [27.47-30.67] | 28.31 [26.62-30.41] | 29.33 [27.74-31.27] | 29.69 [28.4-32.79] |
| first_read_ms | 1.03 [0.9-1.21] | 1.03 [0.87-1.09] | 1.08 [0.93-1.26] | 1.03 [0.93-1.12] |
| sent | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| received_at_end | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 10 [10-10] | 10 [10-10] | 10 [10-10] | 10 [10-10] |
| read_p50_ms | 0.72 [0.68-0.73] | 0.76 [0.71-0.88] | 1 [0.86-1.07] | 1.1 [0.98-1.39] |
| read_p99_ms | 1.12 [0.96-1.51] | 1.19 [0.92-1.56] | 1.68 [1.37-2.64] | 1.5 [1.32-1.9] |
| read_max_ms | 1.12 [0.96-1.51] | 1.19 [0.92-1.56] | 1.68 [1.37-2.64] | 1.5 [1.32-1.9] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 0 [0-0] | 0 [0-0] | 3 [3-3] | 3 [3-3] |
| empty_read_p50_ms | - | - | 1.12 [1.03-1.26] | 0.97 [0.89-1.07] |
| save_p50_ms | 1.86 [1.71-1.91] | 1.95 [1.87-2.08] | 3.01 [2.33-3.65] | 3.01 [2.55-3.29] |
| save_p99_ms | 2.24 [1.89-2.87] | 2.33 [2.18-2.48] | 4.06 [2.94-4.22] | 4.36 [3.74-4.65] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0] | 0 [0-0] | 0.01 [0.01-0.01] | 0 [0-0.01] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_censored | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_anomaly | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_s | 0.07 [0.07-0.07] | 0.07 [0.07-0.07] | 0.03 [0.03-0.04] | 0.04 [0.03-0.04] |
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
| commit_ms | 26.6 [26.55-30.16] | 26.24 [25.79-30.65] | 26.64 [25.92-27.31] | 27.41 [26.14-28.16] |
| first_read_ms | 1.89 [1.76-2.1] | 1.93 [1.62-2.17] | 1.92 [1.77-2.03] | 1.78 [1.69-1.87] |
| sent | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| received_at_end | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 10 [10-10] | 10 [10-10] | 10 [10-10] | 10 [10-10] |
| read_p50_ms | 0.74 [0.7-0.84] | 0.78 [0.77-0.88] | 1.02 [0.95-1.14] | 1.13 [1.08-1.18] |
| read_p99_ms | 1.89 [1.76-2.1] | 1.93 [1.62-2.17] | 10.58 [10.18-11.61] | 10.63 [9.89-11.06] |
| read_max_ms | 1.89 [1.76-2.1] | 1.93 [1.62-2.17] | 10.58 [10.18-11.61] | 10.63 [9.89-11.06] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 2 [2-2] | 2 [2-2] | 3 [2-4] | 3 [3-3] |
| empty_read_p50_ms | 1.44 [1.35-1.49] | 9.23 [1.32-9.65] | 1.91 [1.11-2.13] | 1.72 [1.26-1.9] |
| save_p50_ms | 1.85 [1.75-2.03] | 2.03 [1.86-2.15] | 3.06 [2.41-3.9] | 2.6 [2.39-3.84] |
| save_p99_ms | 3.63 [3.49-3.98] | 3.44 [3.25-4.43] | 4.73 [4.32-5.92] | 4.61 [3.9-6.24] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_censored | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_anomaly | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_s | 2.09 [2.08-2.11] | 2.11 [2.08-2.13] | 2.05 [2.05-2.06] | 2.05 [2.05-2.05] |
| pending_end | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| retry_sum | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| rows_retried | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dead_lettered | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| store_exceptions | 1 [1-1] | 1 [1-1] | 1 [1-1] | 1 [1-1] |
| log_warnings | 1 [1-1] | 1 [1-1] | 1 [1-1] | 1 [1-1] |

Store exceptions and library warnings:

- rep1-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep1-lanes1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep1-lanes4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep1-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep2-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep2-lanes1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep2-lanes4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep2-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep3-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep3-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep3-lanes4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep3-lanes1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep4-lanes4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep4-lanes1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep4-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep4-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep5-lanes1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep5-pooled1: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep5-lanes4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1
- rep5-pooled4: log:Error:LogProcessorTickFailed=1; read-fresh:PostgresException 57P01=1

## P5-restart

| metric | lanes:1 (n=5) | pooled:1 (n=5) | lanes:4 (n=5) | pooled:4 (n=5) |
|---|---|---|---|---|
| dispatch_backends | 2 [1-2] | 2 [1-2] | 4 [4-5] | 4 [4-4] |
| docker_restart_s | 1.15 [1.12-1.17] | 1.13 [1.13-1.15] | 1.15 [1.14-1.15] | 1.17 [1.16-1.19] |
| server_up_s | 1.18 [1.14-1.21] | 1.16 [1.16-1.18] | 1.17 [1.16-1.19] | 1.21 [1.18-1.21] |
| producer_attempts | 2 [2-2] | 2 [2-2] | 2 [2-2] | 2 [2-2] |
| producer_failed | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_time_uncertain | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| commit_ms | 34.73 [32.98-35.32] | 34.61 [30.99-36.69] | 33.66 [31.72-35.04] | 34.42 [33.84-36.86] |
| first_read_ms | 9.93 [9.68-10.02] | 9.52 [8.52-11.13] | 9.75 [9.29-11.18] | 9.59 [9.16-10.14] |
| sent | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| received_at_end | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| read_n | 10 [10-10] | 10 [10-10] | 10 [10-11] | 10 [10-10] |
| read_p50_ms | 0.75 [0.7-0.81] | 0.75 [0.67-0.77] | 1.11 [1.05-1.23] | 1.06 [0.95-1.13] |
| read_p99_ms | 9.93 [9.68-10.02] | 9.52 [8.52-11.13] | 11.18 [9.4-11.3] | 10.42 [9.72-10.75] |
| read_max_ms | 9.93 [9.68-10.02] | 9.52 [8.52-11.13] | 11.18 [9.4-11.3] | 10.42 [9.72-10.75] |
| due_read_n | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| due_read_p50_ms | - | - | - | - |
| empty_read_n | 0 [0-0] | 0 [0-0] | 1 [1-2] | 1 [0-1] |
| empty_read_p50_ms | - | - | 1.55 [1-1.68] | 1.28 [1.12-1.44] |
| save_p50_ms | 1.98 [1.88-2.22] | 1.85 [1.77-2.17] | 3.03 [2.66-3.66] | 2.98 [2.63-4.03] |
| save_p99_ms | 3.22 [2.8-4.17] | 3.23 [2.75-3.98] | 4.66 [4.52-6.05] | 4.48 [3.81-5.24] |
| dispose_p50_ms | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dispose_p99_ms | 0 [0-0.01] | 0 [0-0.01] | 0 [0-0] | 0 [0-0.01] |
| pending_wait_timed_out | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| received | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] | 1,000 [1,000-1,000] |
| duplicates | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| lost | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| foreign | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| unmatched_deliveries | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_censored | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_anomaly | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| recovery_s | 0.08 [0.08-0.1] | 0.08 [0.08-0.08] | 0.06 [0.05-0.71] | 0.05 [0.04-0.05] |
| pending_end | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| retry_sum | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| rows_retried | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| dead_lettered | 0 [0-0] | 0 [0-0] | 0 [0-0] | 0 [0-0] |
| store_exceptions | 1 [1-1] | 1 [1-1] | 1 [1-3] | 1 [1-1] |
| log_warnings | 1 [1-1] | 1 [1-1] | 1 [1-2] | 1 [1-1] |

Store exceptions and library warnings:

- rep1-pooled4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep1-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep1-lanes4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep1-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep2-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep2-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep2-lanes4: log:Error:LogProcessorTickFailed=2; oldest-pending:NpgsqlException/IOException=1; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep2-pooled4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep3-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep3-pooled4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep3-lanes4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep3-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep4-lanes4: log:Error:LogProcessorTickFailed=2; read-due:PostgresException 57P01=1; read-fresh:PostgresException 57P01=1
- rep4-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep4-pooled4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep4-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep5-lanes1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep5-pooled1: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep5-lanes4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1
- rep5-pooled4: log:Error:LogProcessorTickFailed=1; read-due:PostgresException 57P01=1

## Verdict (decision rule applied mechanically)

Clauses: (1a) P1 msg/s not worse: PASS unless the lanes max is below the pooled min. (1b) P1 read p50 lower with non-overlapping ranges: PASS if lanes max < pooled min, FAIL if lanes min > pooled max, otherwise insufficient; 1a and 1b are insufficient if any P1 run is missing or timed out. Per fault phase: (2a) lanes lose nothing: every lanes run has a result with lost = 0, foreign = 0 and pending_end = 0; (2b) retries: mean retry_sum per lanes run <= the pooled mean; (2c) recovery: lanes median recovery_s <= 2x the pooled median, where a run that never received everything counts as +inf (a lanes one FAILs) and a run complete only after the 60 s window keeps its real time. A lanes run without a result FAILs 2a and 2c. A fault phase that did not run counts as insufficient. Switch only if every clause passes for every ConcurrentBatches value.

| cb | 1a drain msg/s | 1b read p50 | 2a P4 lost | 2b P4 retries | 2c P4 recovery | 2a P5 lost | 2b P5 retries | 2c P5 recovery | verdict |
|---|---|---|---|---|---|---|---|---|---|
| 1 | **PASS** pooled 12,167 [11,696-12,762] vs lanes 12,653 [12,033-13,144] | **insufficient (ranges overlap)** pooled 0.82 [0.8-0.87] vs lanes 0.78 [0.75-0.81] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **PASS** pooled 2.11 [2.08-2.13] vs lanes 2.09 [2.08-2.11] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **PASS** pooled 0.08 [0.08-0.08] vs lanes 0.08 [0.08-0.1] | **keep Pooled** |
| 4 | **PASS** pooled 38,505 [30,486-39,415] vs lanes 37,648 [34,870-38,975] | **insufficient (ranges overlap)** pooled 1.06 [0.98-1.16] vs lanes 1.09 [1.05-1.11] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **PASS** pooled 2.05 [2.05-2.05] vs lanes 2.05 [2.05-2.06] | **PASS** lanes lost 0 [0-0], foreign 0 [0-0], pending 0 [0-0] | **PASS** pooled 0 [0-0] vs lanes 0 [0-0] | **PASS** pooled 0.05 [0.04-0.05] vs lanes 0.06 [0.05-0.71] | **keep Pooled** |

**Decision: keep Pooled as the default and document Lanes as opt-in.**

## Limits

- One host runs the client, PostgreSQL and RabbitMQ over localhost: no real network latency, so the gain from reusing connections and prepared statements is understated.
- Faults are an RST-style backend termination (`pg_terminate_backend`) and a server restart; a silent firewall drop (no RST, only Keepalive notices) is not simulated.
- 5 runs per arm show spread, not a distribution; the non-overlap test is strict for that reason.
- Windows timer granularity (~15.6 ms) affects sleeps and the trickle schedule (e2e counts from the intended time), not Stopwatch measurements.
- The idle dispatcher still polls (fresh lane every OutboxProcessorFrequencySeconds, retry lane every RetryPollInterval), so held lanes are not idle for the whole P3 window.
- The timing decorator adds one small object per non-empty batch and its timestamps to both arms.
