# E4: delete-on-complete vs UPDATE + cleanup

Spec: docs/reviews/2026-11-08-research-corpus-vs-code.md section 3. Both arms run the same harness store (ExperimentStore.cs) and differ only in the completion statement: `update` sets processed_on_utc and a cleanup loop deletes processed rows; `delete` deletes the row on completion (the cleanup loop still runs and finds nothing).

Each cell is min / **median** / max over fresh processes; the per-process values (sorted) show the distribution. Ratio = delete median / update median.

## Environment

| Item | Value |
|---|---|
| utc | 2026-11-08T20:33:41.5675141+00:00 |
| cpu | AMD Ryzen 9 9900X 12-Core Processor |
| logicalCores | 24 |
| hostMemoryBytes | 50640039936 |
| os | Microsoft Windows 10.0.26200 |
| runtime | .NET 10.0.10 |
| npgsql | 10.0.3.0 |
| rabbitMqClient | 7.0.0.0 |
| gitCommit | c7d4ab70dc38964ea8015c12d2da7b35f80c6cd6 |
| gitUncommittedTrackedFiles | 128 |
| docker | 29.5.3 Docker Desktop NCPU=20 MemTotal=33653682176 |
| args |  |
| container:55432:outbox-comparisons-pg | postgres:17-alpine NanoCpus=0 Memory=0 CpusetCpus= ShmSize=67108864 Cmd=[postgres] |
| container:55672:outbox-comparisons-rabbit | rabbitmq:4-alpine NanoCpus=0 Memory=0 CpusetCpus= ShmSize=67108864 Cmd=[rabbitmq-server] |
| postgres | PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit |
| pg:autovacuum | on |
| pg:autovacuum_naptime | 1min |
| pg:autovacuum_vacuum_cost_delay | 2ms |
| pg:autovacuum_vacuum_cost_limit | -1 |
| pg:autovacuum_vacuum_insert_scale_factor | 0.2 |
| pg:autovacuum_vacuum_scale_factor | 0.2 |
| pg:autovacuum_vacuum_threshold | 50 |
| pg:checkpoint_timeout | 5min |
| pg:default_toast_compression | pglz |
| pg:fsync | on |
| pg:full_page_writes | on |
| pg:max_wal_size | 1GB |
| pg:shared_buffers | 128MB |
| pg:synchronous_commit | on |
| pg:track_counts | on |
| pg:wal_compression | off |
| pg:wal_level | replica |

## 512 B text (666 B JSON per message), update n=3, delete n=3

| Metric | Unit | update (min / median / max) | delete (min / median / max) | ratio | update values | delete values |
|---|---|---|---|---:|---|---|
| WAL per message, sustained window (incl. cleanup) | B/msg | 1706.4 / **1714.19** / 1724.58 | 1110.87 / **1116.48** / 1118.68 | 0.651 | 1706.398, 1714.19, 1724.583 | 1110.867, 1116.482, 1118.677 |
| Latency p95, due time to receipt | ms | 8.62 / **8.77** / 8.91 | 8.41 / **8.52** / 28.4 | 0.972 | 8.624, 8.767, 8.911 | 8.412, 8.52, 28.403 |
| Latency p99 | ms | 9.59 / **10.39** / 17.04 | 9.36 / **9.56** / 38.86 | 0.92 | 9.587, 10.392, 17.038 | 9.363, 9.557, 38.859 |
| Latency p50 | ms | 6.81 / **6.85** / 6.9 | 6.66 / **6.92** / 7.05 | 1.011 | 6.808, 6.847, 6.897 | 6.66, 6.922, 7.053 |
| Sustained rate achieved | msg/s | 999.64 / **1000.04** / 1000.44 | 999.89 / **999.89** / 1000.07 | 1 | 999.644, 1000.044, 1000.444 | 999.889, 999.889, 1000.067 |
| Backlog drain throughput | msg/s | 6798.05 / **12509.12** / 13440.45 | 14706.66 / **15172.21** / 15892.19 | 1.213 | 6798.055, 12509.119, 13440.454 | 14706.663, 15172.209, 15892.195 |
| WAL per message, backlog drain (insert+dispatch) | B/msg | 1958.62 / **1981.05** / 1983.14 | 1052.82 / **1053.51** / 1054.47 | 0.532 | 1958.622, 1981.054, 1983.138 | 1052.822, 1053.507, 1054.466 |
| n_dead_tup at window end | tuples | 35222 / **35231** / 42231 | 12249 / **18127** / 20145 | 0.515 | 35222, 35231, 42231 | 12249, 18127, 20145 |
| n_dead_tup max in window | tuples | 42231 / **48109** / 57141 | 23056 / **25061** / 31102 | 0.521 | 42231, 48109, 57141 | 23056, 25061, 31102 |
| n_dead_tup trend (least squares) | tuples/s | 220.17 / **495.64** / 593.67 | 128.12 / **157** / 206.59 | 0.317 | 220.174, 495.641, 593.674 | 128.117, 157.005, 206.587 |
| TOAST n_dead_tup at window end | tuples | 0 / **0** / 0 | 0 / **0** / 0 |  | 0, 0, 0 | 0, 0, 0 |
| Table+TOAST+index size at window end | bytes | 35807232 / **41582592** / 42860544 | 15212544 / **17850368** / 22233088 | 0.429 | 35807232, 41582592, 42860544 | 15212544, 17850368, 22233088 |
| Cleanup time in window, total | ms | 206.38 / **225.3** / 279.06 | 27.22 / **27.91** / 28.66 | 0.124 | 206.38, 225.304, 279.063 | 27.224, 27.912, 28.655 |
| Cleanup time per 1k messages | ms | 4.59 / **5.01** / 6.2 | 0.6 / **0.62** / 0.64 | 0.124 | 4.586, 5.009, 6.199 | 0.605, 0.62, 0.637 |
| Cleanup cycle, slowest | ms | 55.82 / **57.26** / 78.44 | 19.09 / **19.56** / 21.18 | 0.342 | 55.822, 57.264, 78.439 | 19.093, 19.556, 21.179 |
| Autovacuum runs during the run | runs | 1 / **1** / 1 | 1 / **1** / 1 | 1 | 1, 1, 1 | 1, 1, 1 |

n_dead_tup during the window (median across processes, by second since producer start):

| s | update | delete |
|---:|---:|---:|
| 10 | 0 | 0 |
| 15 | 5030 | 5016 |
| 20 | 20100 | 10027 |
| 25 | 25116 | 15038 |
| 30 | 40103 | 20052 |
| 35 | 45105 | 25061 |
| 40 | 11185 | 6101 |
| 45 | 16194 | 9113 |
| 50 | 31218 | 14121 |

## 8192 B text (8921 B JSON per message), update n=3, delete n=3

| Metric | Unit | update (min / median / max) | delete (min / median / max) | ratio | update values | delete values |
|---|---|---|---|---:|---|---|
| WAL per message, sustained window (incl. cleanup) | B/msg | 10897.82 / **10945.32** / 11492.71 | 10444.34 / **10493.45** / 10560.63 | 0.959 | 10897.824, 10945.318, 11492.711 | 10444.338, 10493.45, 10560.628 |
| Latency p95, due time to receipt | ms | 10.23 / **39.33** / 1198.68 | 10.09 / **24.66** / 31.5 | 0.627 | 10.229, 39.33, 1198.676 | 10.088, 24.658, 31.5 |
| Latency p99 | ms | 11.52 / **732.85** / 2638.81 | 11.26 / **31.66** / 46.59 | 0.043 | 11.515, 732.854, 2638.809 | 11.262, 31.657, 46.593 |
| Latency p50 | ms | 7.96 / **9.07** / 20.43 | 7.96 / **8.35** / 8.48 | 0.92 | 7.961, 9.068, 20.434 | 7.958, 8.346, 8.479 |
| Sustained rate achieved | msg/s | 999.91 / **999.98** / 1000.2 | 999.44 / **999.82** / 1000.13 | 1 | 999.911, 999.978, 1000.2 | 999.444, 999.822, 1000.133 |
| Backlog drain throughput | msg/s | 4059.05 / **5409.23** / 5628.43 | 3645.98 / **4737.91** / 4746.17 | 0.876 | 4059.045, 5409.229, 5628.43 | 3645.976, 4737.909, 4746.169 |
| WAL per message, backlog drain (insert+dispatch) | B/msg | 10417.06 / **10517.9** / 10751.92 | 10303.81 / **10520.73** / 11056.63 | 1 | 10417.058, 10517.902, 10751.917 | 10303.814, 10520.728, 11056.634 |
| n_dead_tup at window end | tuples | 20153 / **22351** / 38513 | 10142 / **15091** / 17182 | 0.675 | 20153, 22351, 38513 | 10142, 15091, 17182 |
| n_dead_tup max in window | tuples | 46321 / **61490** / 72294 | 26092 / **34208** / 38118 | 0.556 | 46321, 61490, 72294 | 26092, 34208, 38118 |
| n_dead_tup trend (least squares) | tuples/s | 191.54 / **295.16** / 492.17 | -125.49 / **138.59** / 218.71 | 0.47 | 191.543, 295.164, 492.171 | -125.492, 138.586, 218.707 |
| TOAST n_dead_tup at window end | tuples | 200945 / **201130** / 201770 | 265805 / **266345** / 266425 | 1.324 | 200945, 201130, 201770 | 265805, 266345, 266425 |
| Table+TOAST+index size at window end | bytes | 512073728 / **512294912** / 512360448 | 500572160 / **501334016** / 502587392 | 0.979 | 512073728, 512294912, 512360448 | 500572160, 501334016, 502587392 |
| Cleanup time in window, total | ms | 1000.3 / **1356.18** / 2104.22 | 25.56 / **26.98** / 27.06 | 0.02 | 1000.3, 1356.181, 2104.215 | 25.556, 26.979, 27.06 |
| Cleanup time per 1k messages | ms | 22.23 / **30.14** / 46.75 | 0.57 / **0.6** / 0.6 | 0.02 | 22.231, 30.138, 46.751 | 0.568, 0.599, 0.602 |
| Cleanup cycle, slowest | ms | 224.12 / **468.3** / 841 | 18.98 / **19.44** / 20.28 | 0.042 | 224.121, 468.299, 840.996 | 18.978, 19.442, 20.279 |
| Autovacuum runs during the run | runs | 1 / **1** / 1 | 1 / **1** / 1 | 1 | 1, 1, 1 | 1, 1, 1 |

n_dead_tup during the window (median across processes, by second since producer start):

| s | update | delete |
|---:|---:|---:|
| 10 | 0 | 0 |
| 15 | 5018 | 5062 |
| 20 | 20342 | 10095 |
| 25 | 25604 | 15138 |
| 30 | 41198 | 20161 |
| 35 | 46321 | 25176 |
| 40 | 60477 | 3050 |
| 45 | 3154 | 6072 |
| 50 | 18294 | 11081 |

Warning: in 1 run(s) the producer fell more than 1 s behind schedule (producer_max_lag in runs.csv); latency there includes producer delay by design (due-time stamping).

## Method and limits

- Per run: TRUNCATE, reset table stats, CHECKPOINT, then a fixed-rate open-loop producer (Array writer, all due messages per wake-up in one transaction) for warm-up + window; the library's OutboxBackgroundService dispatches through RabbitMqOutboxPublisher (persistent, confirmed, durable classic queue) to an in-process consumer.
- Latency = receipt time minus the message's scheduled due time (coordinated-omission safe); only messages due inside the window count.
- WAL per message = pg_current_wal_lsn delta over the window / messages produced in the window. It is server-wide WAL: producer inserts, completion, cleanup and any autovacuum.
- Backlog drain: after the window, one transaction inserts the backlog; throughput = backlog / (commit to last receipt). The window's dead tuples are still in the table.
- Cleanup = the library's processed-row DELETE (batches of 1000, MATERIALIZED + SKIP LOCKED) with `processed_on_utc < clock_timestamp() - retention`, on a shortened cadence. The library default runs every 300 s with 7 d retention; this run shortens both (see args) so cleanup actually works inside the window.
- Shortened from the spec's 1 h to the window in args to fit the ~15 min budget; autovacuum (naptime 60 s by default) may run zero or one time per run, so this measures the short-term trend, not steady-state bloat. The 128 KiB payload from the spec is not run by default (pass --payloads 512,8192,131072).
- Payload text is seeded random base64 (incompressible), so 8 KiB values are TOASTed out of line rather than pglz-compressed.
- The store is a harness prototype for both arms (no command pooling, payloads copied to byte[]), so absolute msg/s is below the library store; the comparison is between arms.
- One host shared by client, PostgreSQL and RabbitMQ.
