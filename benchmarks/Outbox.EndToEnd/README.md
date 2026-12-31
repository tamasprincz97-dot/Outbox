# Outbox to inbox benchmark

[Performance next steps](../../docs/performance/next-steps-2026-12-23.md): setup, evidence checks, experiment commands, decision rules and integration notes.

The producer writes a business row and an outbox event in one PostgreSQL transaction. The receiver deduplicates the delivery, enters the business handler, and commits its business row before settling the delivery. Each run reconciles the producer row, processed outbox row, inbox marker, and business effect by ID.

See the [overnight matrix results](../../docs/performance/e2e-matrix-results-2026-12-04.md) and [fixed-rate batching follow-up](../../docs/performance/e2e-paced-batching-follow-up-2026-12-04.md) for the RabbitMQ comparisons and completed Kafka retry.
The [local validation plan](../../docs/performance/e2e-local-validation-2026-12-04.md) gives Windows commands and separate confirmation criteria for throughput and latency. The [8 KiB results and chart](../../docs/performance/e2e-local-results-and-decisions-2026-12-04.md) compare the available historical runs.

The [runtime study results](../../docs/performance/pr40-benchmark-evidence.md) explain which archived measurements apply to the notifier and AMQP comparisons.

## Check the report format

Build with `dotnet build -c Release benchmarks/Outbox.EndToEnd`. Point `OUTBOX_COMPARISON_CONNECTION` and `OUTBOX_COMPARISON_AMQP` at disposable PostgreSQL and RabbitMQ services with AMQP 1.0 enabled. Run `python3 benchmarks/Outbox.EndToEnd/check-reports.py` from the repository root. The check creates test databases and queues. It exercises a complete run, asynchronous commit, a partial drain and an unreachable broker. `PathTests` covers the direct path, the planted faults and the cleanup; its checkpoint test needs `OUTBOX_CHECK_PSQL`, a command that runs SQL on the server, such as `docker exec <id> psql -U postgres`. `CounterTests` in the same file needs no services: `python3 benchmarks/Outbox.EndToEnd/check-reports.py CounterTests`. The partial drain and the unreachable broker intentionally expect the harness to exit with an error and write an incomplete report.

## Consumer SQL and queue diagnostics (ideas 23–25)

`--inbox-business-mode per-message` is the default. `per-group` inserts the newly claimed IDs with one
`unnest` inside the inbox transaction for `npgsql`, `ef-raw` or `ef-pooled-raw`. It does not change the
claim limit. Tracked EF writes and empty handlers reject this option. With `--probe-inbox-replay 1`, the
grouped variant also checks rollback on a conflicting second business ID. Compare worker dequeue to
business commit, **not** handler entry: the latter moves when the first row no longer waits for SQL.

Use the Release build and explicit disposable services above. Four pairs, Server GC, 3,000/s, 60 s
per run (pass `15` as the second shell argument for the [short pilot](../../docs/performance/pilots-2026-12-23.md)).
Leave both output directory names unused. The Python tool also accepts the four historical December 7
producer variants. It validates complete cohorts, emits per-run summaries and 100 ms bins, and does
not require live services. It is specific to the stated workload, not a general report parser.

```bash
cd benchmarks/Outbox.EndToEnd
bash inbox-sql-pairs.sh sql-runs
python3 queue_timeline.py sql-analysis sql-runs/r*.json
python3 -m unittest test_queue_timeline
```

## Producer stage diagnostics (idea 2)

`--producer-diagnostics 1` shows what a busy producer waits for. It needs a paced run and `--output`, and writes three
files beside the report. All times are milliseconds since the measured start.

| File | One row per | Content |
| --- | --- | --- |
| `*.producer-ops.csv` | Committed producer transaction | `scheduledMs`, `offeredMs`, `startedMs` (a producer took it), `acquiredMs` (unit of work open, connection leased), `preparedMs` (events serialized), `businessMs` (business insert returned), `committedMs` and `releasedMs` (unit disposed, the producer is free) |
| `*.producer-samples.csv` | Sampler tick, about every 10 ms | Client time before and after the query, server time, WAL insert and flush positions, WAL sync counters, GC pause total and thread pool state |
| `*.producer-waits.csv` | Tick and group of backends | Role, `commit` or `other` statement, state, wait event, whether the transaction is older than 50 ms, and the number of backends |

Read them with these limits in mind:

- `businessMs` to `committedMs` is **one** span: the outbox insert and `COMMIT` are one library call. The waits show how much
  of it is the commit. No file holds a flush time per transaction.
- `preparedMs` to `businessMs` is one round trip too. It holds the pooled connection's session reset, `BEGIN` and the
  business insert, so it is not the cost of the insert alone.
- The role comes from the tables a backend has locked: `bench_producer`, `outbox.inbox_messages`, or another outbox table for
  the dispatcher. Locks are held until the commit record is flushed. A client backend without such a lock is `other`,
  and so is one whose transaction began while the sampler's query ran. Background processes such as `walwriter` appear
  under their own type.
- Servers publish the WAL sync counters about once per second. Use the flush position for anything shorter.
  They are empty on PostgreSQL 18, which moved them to `pg_stat_io`.
- The sampler raises `commits` but not `writeTransactions`, and its queries appear in the statements file. Use a
  separate diagnostic run, and compare it with a run without the option before trusting its times.

```bash
cd benchmarks/Outbox.EndToEnd
bash producer-stages.sh stage-runs
python3 producer_stages.py stage-analysis stage-runs/r*.json
python3 -m unittest test_producer_stages
```

`producer-stages.sh` runs four alternating pairs with the option off and on, 60 s each, with the
[control](../../docs/performance/performance-ideas-2026-12-22.md) of 4 producers. `producer-stages.sh NEW_DIR 60 8` takes 8
producers, as `inbox-sql-pairs.sh` does. `producer_stages.py` checks that the operations add up to the report and writes
`stages.csv`, `windows.csv` (100 ms), `waits.csv`, `runs.csv` and `overhead.csv`. Each window of the offer time is `growing`
(more operations admitted than started), `backlog` (not growing, but more operations queued than there are producers) or
`steady`. A full queue drops offers and cannot grow, so read the first two together. Windows after the last offer are
`drain`; the shares and waits leave them out. `overhead.csv` compares the two arms. Only a pair with a similar
`msPerWalSync` says anything about the cost of the option; otherwise the difference is the disk's. Start PostgreSQL with
`PG_TRACK_WAL_IO_TIMING=on`, or that value is 0.

## Paired EF inbox measurements

Use the Release build and explicit disposable services above. The RabbitMQ 0-9-1 pairs use ordinary and
pooled EF factories, alternately first in each round. Each process runs one workload on a new database
with 2,000 warm-up deliveries, 8 consumers, one message per inbox transaction and 8 KiB JSON. The
full-size comparison repeats the [2026-12-18 workload](../../docs/performance/allocation-summary-2026-12-18.md#ef-inbox-pooling)
(140,000 offers at 2,000/s) and adds a lower rate.

```bash
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-full --rounds 6 --seconds 70 --rates 500 2000
# Only the 2026-12-18 pair: tracked rows at 2,000/s.
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-tracked --rounds 4 --seconds 70 --rates 2000 --handlers tracked
# Smaller bursts for a separate low-rate control. Do not mix with the batch-100 pairs.
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-low --rounds 6 --seconds 70 --rates 250 --producer-batch 10
```

Use a new directory each time. The runner retains the per-process reports and logs, including failed
latency screens, and writes selected report fields to `pairs.jsonl` in execution order. Compare like
handlers within a round. `ef` and `ef-pooled` track a business row; `-raw` inserts it with SQL in the
inbox transaction. `-empty` is the exception to the business write described above: the benchmark
still validates the payload and commits the inbox marker, but asserts **zero** receiver business rows.
`businessCommitted` and the commit latency in this control refer to that marker-only commit.
See [EF experiment results](../../docs/performance/ef-2026-12-22.md) for the 70-second pairs, the pilot and the save benchmark.

## Run locally

Use PowerShell 7.2 or newer and disposable benchmark services. The matrix runner starts the required Compose services on the repository's fixed loopback ports, builds once, records the source commit and worktree state, and writes the plan, per-arm raw JSON and logs, and a summary CSV. A failed arm makes the runner exit with a failure status.

```powershell
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Smoke
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Full -PlanOnly
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Rabbit -OfferedRate 1500,3000
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Kafka -OfferedRate 250,500
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Full -Stage Storage -Rounds 5
```

| Profile | What it exercises |
| --- | --- |
| `Smoke` | Five broker routes and four inbox modes, plus paced load, producer rollback, committed-message replay, and durable reconciliation. |
| `Rabbit` | Four controlled combinations of dispatcher batches (1 and 4) and inbox cap (1 and 16), then publisher one-channel, separate-connection, and quorum variants. |
| `RabbitBatching` | Paced RabbitMQ AMQP 0.9.1 with caps 1/4/8/16 and dispatcher batch counts 1/2/4 at 1,500/3,000/4,500/6,000 offered messages/s. Defaults to eight inbox workers, direct Npgsql, one round, and 60 s of offers in each arm. |
| `Kafka` | Offset cadence with one worker and inbox cap 1, plus ordered partition-scaling variants. |
| `Full` | Four body sizes and worker anchors across brokers, an inbox provider grid, and the PostgreSQL layout and writer grid. `-Stage` limits the work. `-IncludeTuned` adds batch inbox candidates to the broker screen. |

Use the same quiet host for all arms, with at least five interleaved pairs to confirm timing differences. Treat Windows and WSL results as separate local screens, even on the same machine. Run without suites, other benchmarks, or overlapping workloads using the same Docker services. Use `-PlanOnly` to inspect arm settings and run order without starting a service. `-NoBuild` reuses a Release binary and records its hash. With `-NoBuild -BinaryDirectory <path>`, you can select a complete copy of the Release output independently of rebuilds in that checkout. Timing and provenance files live under `bin/matrix` unless `-OutputRoot` is specified.

### Compare inbox batching at fixed load

Each `RabbitBatching` arm offers `rate × window seconds` events. It uses 8 KiB JSON events, four producer workers (`-Producers` changes the count), and a classic queue. Change the inbox worker count with `-InboxWorkers`, for example `-InboxWorkers 4,8,16`. Each producer transaction writes one business operation and its outbox events atomically. Use `-ProducerBatch 1,3,5,10` to compare event counts per operation. The default is five. The historical `Rabbit` profile keeps its 100-event producer groups and one business row per event. The dispatcher can claim up to 100 outbox rows accumulated across several transactions. Supply `-Inbox` to compare providers with matched settings. Within each rate and round the runner shuffles the selected arms with a recorded seed.

```powershell
# Inspect the full four-rate screen
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -PlanOnly

# Compare one operation emitting 1, 3, 5, or 10 events at the same event rate
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 1500 `
  -ProducerBatch 1,3,5,10 -InboxCap 16 -DispatcherBatches 1 -WindowSeconds 60 -PlanOnly

# Compare layout and completion while keeping Array and five events per operation fixed
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 1500 `
  -InboxCap 16 -DispatcherBatches 1 -OutboxLayout single,split `
  -OutboxCompletion mark-processed,delete-message,delete-inline -PlanOnly

# Example matched repeats with a 100 ms screening budget
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 3000,4500 `
  -InboxCap 4,8 -DispatcherBatches 1,4 -Rounds 5 -WindowSeconds 60 -P99BudgetMs 100

# Match raw business SQL and vary the inbox unit of work
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 3000 `
  -Inbox npgsql,ef-raw -InboxCap 1,4,16 -DispatcherBatches 1 -ProducerBatch 3 `
  -Rounds 5 -WindowSeconds 60 -P99BudgetMs 100
```

Use the workload's first-entry p99 budget. Compare both half-window commit-cohort p99 values, in-window committed events and entries, both backlog slopes, drops and actual mean group size in the CSV. The report distinguishes producer transactions, business rows, and events. At a fixed event rate, changing events per operation changes the operation rate. A passing arm reconciles durable delivery. Its separate budget verdict tells you whether the paced screen criteria held.

### Compare one tuning option at a time

`-CompareOption` pairs each setting with its control within the selected rate, workload, and round. `no-reset-on-close` and `async-dispatch-commit` keep the dedicated PostgreSQL dispatch pool on both sides. `dispatch-source` separately compares that pool with the shared pool. The valid comparison names also include `commit-with-insert`, `claim-with-save`, `batch-publish`, `publisher-connection`, `publish-parallelism`, and `wake-mode`.

```powershell
# Fixed-rate comparison using five events from one business operation
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -ProducerBatch 5 `
  -InboxCap 16 -DispatcherBatches 1 -OfferedRate 1500,3000 -WindowSeconds 60 `
  -P99BudgetMs 100 -Rounds 5 -CompareOption no-reset-on-close,async-dispatch-commit,commit-with-insert -PlanOnly

# Add paired burst controls with the same business transaction shape
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -ProducerBatch 5 `
  -InboxCap 16 -DispatcherBatches 4 -OfferedRate 4500 -IncludeBurst -Messages 60000 `
  -P99BudgetMs 100 -Rounds 5 -CompareOption claim-with-save,batch-publish,publisher-connection -PlanOnly
```

For maximum sustainable throughput, compare the highest offered rate that meets the same tail budget, drops, backlog, and durable reconciliation criteria in the repeated runs. Use burst throughput to measure how quickly a configuration clears a backlog. For minimum latency, compare p99 at the same offered rate and distinguish producer-side latency, observed commit to first entry, and business commit to settlement. When both arms run in the same invocation, `tuning-pairs.csv` records the candidate-minus-control entry rate and p99 for each matched round.

## Running on WSL2

A tuned WSL2 Ubuntu 24.04 distro on the workstation serves as the Linux host for timing sessions.

1. Install the distro from Windows with `wsl --install -d Ubuntu-24.04` and create the Linux user.
2. Clone the repository inside the Linux file system, for example under `~/Outbox`. A clone under `/mnt/c` sends every file access through the Windows file system and does not give Linux results.
3. From the clone, run `bash benchmarks/Outbox.EndToEnd/setup-wsl.sh` to see the state of each item, then `bash benchmarks/Outbox.EndToEnd/setup-wsl.sh --yes`. The script enables systemd, removes the Windows PATH from the distro, installs Docker Engine with the compose plugin, the .NET SDK and PowerShell 7, and disables the timers that can fire during a long session. After a change to `/etc/wsl.conf`, run `wsl --shutdown` in Windows, open the distro again and run the script once more. Log in again after the script adds the user to the `docker` group.
4. Quit Docker Desktop for the whole session. Its own distro runs in the same virtual machine as the Ubuntu distro and competes for its CPUs, memory and disk. Turn off sleep on the Windows side as well, because the session script cannot hold Windows awake from inside WSL.
5. Run `pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -PlanOnly` to check the plan, then the same command without `-PlanOnly`.

Results land in `~/.local/share/OutboxExperiments/quiet-<UTC time>/`: `session-summary.txt`, `session-arms.csv`, the per-arm results under `results/`, and `preflight.txt`, which records the kernel, clock source, pressure, Docker engine, file system and `pg_test_fsync` figures of the session. Keep `preflight.txt` with any result taken from the session.

### PostgreSQL disk counters

Every run reads `pg_stat_wal`, `pg_stat_io`, the checkpointer and background writer counters and the run database's `xact_commit` right before its measured window and again after the load has stopped and the connection pools are closed. The full delta goes to a `*.pg-io.csv` file beside the run's JSON, and the report's `postgresDisk` object carries (`postgresDiskScope` says so: these counters span load, drain, verification and host stop, unlike the process figures) the columns that reach `summary.csv` and `session-arms.csv`:

| Column | Meaning |
| --- | --- |
| `walSyncs`, `walSyncMs` | WAL flushes to disk and the time they took. Server-wide, so they include the dispatcher, the inbox and background processes. |
| `walWrites`, `walWriteMs`, `walBytes` | WAL buffer writes, their time, and the WAL volume. |
| `commits` | Committed transactions of the run's database (`xact_commit`), including those that wrote nothing. Npgsql's session reset is one of these on every reuse of a pooled connection, so this is about twice the number of writing transactions. |
| `writeTransactions` | Transaction ids assigned on the server during the window: the producer, dispatcher and inbox transactions. A transaction that neither wrote nor locked a row gets no id. One that rolled back counts, and so does each savepoint that wrote. |
| `walSyncsPerSecond`, `msPerWalSync`, `commitsPerWalSync`, `writeTransactionsPerWalSync` | Derived over the loaded wall time, from the first snapshot until the host stopped. Write transactions per sync shows how much group commit there is; commits per sync overstates it. |
| `walSyncTimeRatio` | Cumulative cluster WAL sync time over the same wall time. Concurrent syncs overlap, so this is a ratio, not a share, and can exceed 1. Reports before December 2026 called it `walSyncTimeShare`. |
| `trackWalIoTiming` | The server's `track_wal_io_timing`. When it is `off`, the time columns are zero. |
| `checkpointsInWindow`, `otherClients`, `otherDatabaseWrites`, `disturbed`, `disturbedReason` | Whether something else shared the server during the window. |

A run is marked `disturbed` when another client backend was connected at either snapshot, or when rows changed in another database. The run's own `CREATE DATABASE` and `DROP DATABASE` lie outside the window, and its own connections do not count. The session summary leaves disturbed runs out of its medians, counts them per arm and lists each with its reason; a disturbed run does not fail the session. A checkpoint belongs to the load, so it is counted in `checkpointsInWindow` and does not mark a run. Reports from before 2026-12-29 marked it as disturbed.

A paced report also holds `postgresWindow`: for each half of the measurement window the number of timed checkpoints (`checkpoint_timeout` passed) and requested ones (the WAL reached `max_wal_size`, or somebody asked) and the WAL bytes, and the values of `max_wal_size`, `checkpoint_timeout` and `checkpoint_completion_target`. The server counts a checkpoint near its start, and it can run on into the next half; `pg.log` of a quiet run has both ends.

The session script starts PostgreSQL with `track_wal_io_timing=on` (`PG_TRACK_WAL_IO_TIMING` in `compose.yml`) and recreates a running server that lacks it. `preflight.txt` records the setting and `pg_test_timing`, whose clock cost decides the overhead of the timing.

### A fresh server per run

Before every run outside DiskProof and MemoryLadder the session recreates PostgreSQL: the ordinary server on disk, or the tmpfs server under `-InMemory` with its `PG_*` settings and memory check. After the recreate come the `ANALYZE`, `CHECKPOINT` and 2 s pause described under DiskProof, and `track_wal_io_timing` stays on. Matrix phases pass the recreate to `run-matrix.ps1 -BeforeEachCase`, which runs it before every case and never under `-PlanOnly`; the `Producer` and `Kafka` runs recreate before their own run. A failed recreate fails that run and the phase goes on, as any failed case does. DiskProof and MemoryLadder keep their own recreates, RabbitMQ and Kafka are not recreated per run, and the functional smoke runs without.

Why: without it, runs later in a phase start from a different state (WAL, bloat, autovacuum, cache) than early ones. On 2026-12-07 the first tuning round met the screen in 11 of 16 runs against 3 of 16 in later rounds.

Readiness and DispatchCheck get a fresh server per run as well; their thresholds, arms and seeds are unchanged.

Cost: about 20 s per run, not yet measured. The plan line counts the recreates and adds their time; the default phase list has 250 such runs, about 83 minutes more.

A fresh disk server is not production-like. The recreate keeps the data directory, so the server restarts with an empty cache, and every run creates its own database, which is therefore empty and unbloated; a production database is neither. The tmpfs server starts from a fresh `initdb`.

`-SharedServer` reuses the ordinary PostgreSQL server across ordinary phases and recreates it once per in-memory phase. DiskProof and MemoryLadder keep their own setup. With per-case recreation, the `containers` entry of a matrix `manifest.json` describes the server at series startup. Per-arm reports carry the measured settings.

### The DiskProof phase

The session's last phase runs the Ladder's arm at 3,000 events/s in four arms per round: `control` on the ordinary server, `async-commit` with `--async-commit 1`, `tmpfs` with the data directory in memory (`benchmarks/compose.tmpfs.yml`) and `big-buffers` with 8 GB `shared_buffers` (`benchmarks/compose.bigbuffers.yml`). Each round recreates PostgreSQL three times and the phase always leaves the ordinary server running. The tmpfs server starts empty and the big-buffers server restarts with an empty buffer cache; the harness creates its own database for every run in any case.

These arms are diagnostics, not results. They show which disk cost limits the rate; none of them is a configuration the library runs in. The session summary lists them in a section of their own, and `session-arms.csv` marks them with `diagnostic = True`. How to read them is in `docs/performance/disk-bottleneck-diagnosis-guide.md`.

After every recreate as tmpfs, the script runs `ANALYZE` in every database that allows connections (`vacuumdb --all --analyze-only`), then a `CHECKPOINT`, which returns before the run starts, and waits 2 s. Without the `ANALYZE`, autovacuum analyzes the fresh server's databases during the first run, and those row writes in other databases mark the run disturbed. The checkpoint writes the pages the `ANALYZE` changed before the measured window instead of inside it.

### The MemoryLadder and DispatchCheck phases

Neither phase is in the default list; name them in `-Phase`, for example `-Phase MemoryLadder` or `-Phase Smoke,DispatchCheck`.

`MemoryLadder` runs the Ladder's control topology with 8 producer workers (the script's other arms use 4) on the tmpfs server at 3,000, 4,000, 5,000, 6,000 and 8,000 events/s, `-Rounds` rounds with the rates shuffled in each round. Its rows are diagnostics like DiskProof's: they show where the application stops keeping up once the disk is out of the way. The phase:

1. Stops Kafka, which no ladder arm uses, so its memory is free for the phase.
2. Recreates RabbitMQ once with `benchmarks/compose.rabbitmem.yml`: its data directory `/var/lib/rabbitmq` on a 4 GB tmpfs with a 6 GB `mem_limit`. The recreate passes `-V`, so the container gets a fresh anonymous volume instead of the previous one on the same path. RabbitMQ has no health check, so after every recreate the script waits until `rabbitmq-diagnostics -q check_port_connectivity` succeeds in the container, and fails the phase after 60 s. The check runs as the `rabbitmq` user (`docker exec -u rabbitmq`): run as root on a fresh volume, the CLI writes a root-owned `.erlang.cookie` before the broker starts, and the broker then cannot read it.
3. Before every run, recreates PostgreSQL on tmpfs with `PG_TMPFS_SIZE=12g`, `PG_MEM_LIMIT=14g` and `PG_MAX_WAL_SIZE=16GB`, then runs the same memory check as the in-memory comparison session. With Kafka stopped, the normal budget is 19 GiB before subtracting container use. A memory refusal stops the ladder. A fresh server per run isolates rows and WAL from earlier arms. At 8,000 events/s a 60 s window writes roughly 4 GB of rows and up to about 5 GB of WAL.
4. After every run, reads `df` of the PostgreSQL tmpfs. Above 75 % it ends the phase with a capacity stop: a warning, not a failure and not a disturbance, because a full tmpfs crashes PostgreSQL. The remaining runs are skipped.
5. At exit, resets the three variables and attempts to restore ordinary PostgreSQL and RabbitMQ and restart Kafka. A restoration failure appears in the session summary.

`compose.tmpfs.yml` reads `PG_TMPFS_SIZE` (default `12g`), `PG_MEM_LIMIT` (default `16g`, for `mem_limit` and `memswap_limit`) and `PG_MAX_WAL_SIZE` (default `4GB`); DiskProof keeps the defaults. A checkpoint inside the window is counted in the report and marks neither a disturbance nor a limit. The time estimate counts each ladder arm with its drain timeout from the paced options (`rate × window / 1500` seconds, at least 60) and 30 s for every recreate.

`DispatchCheck` runs the control at 1,500 events/s with 1 and 2 dispatcher batches and inbox caps 1 and 4, `-Rounds` rounds, through `run-matrix.ps1`, which shuffles the arms within each round. `-DispatchCheckCap1Rate` (default 1500) sets the offered rate of the cap-1 arms; when it differs from 1,500 the phase runs two matrix series, in `results/dispatchcheck/cap1` and `results/dispatchcheck/cap4`. `-Seed` passes a shuffle seed to `run-matrix.ps1` for every matrix phase; without it `run-matrix.ps1` uses its own default.

The merge gate for the `ConcurrentBatches` default reads DispatchCheck as follows. The pass criteria are in item 6 of [Next measurements](../../docs/performance/quiet-session-wsl-2026-12-07.md#12-next-measurements), with the Readiness result of 2026-12-09 (NO-GO).

- Pilot, not counted: `-Phase DispatchCheck -Rounds 1 -Seed 20261208`. It runs all four arms; only `cb1-cap1` is read. If it fails the sustainable screen, the counted runs use a lower `-DispatchCheckCap1Rate`.
- Counted: `-Phase Preflight,DispatchCheck` with the default 5 rounds. Reruns are `-Phase Preflight,DispatchCheck -Rounds 1` with a new run folder, the first with `-Seed 20261209` and the second with `-Seed 20261210`; at most two. `Preflight` adds `preflight.txt`, which a Readiness GO needs (below); it changes no arm.
- A pair is the `cb1` and `cb2` arm with the same run folder, round and cap. A pair is disturbed, and dropped, when `|a - b| / min(a, b) > 0.15` on `msPerWalSync` from `session-arms.csv`, or when either value is empty (a run without WAL syncs). A run marked disturbed also drops its pair.

After DispatchCheck the script writes `dispatchcheck-pairs.csv` in the run folder: one line per `cb1` and `cb2` run with the same round and cap in that run folder. The split `cap1` and `cap4` series pair the same way, because arm names carry the cap. The file only reports: the gate is still decided by the rule above, and a failed 2-batch run may be a gate failure, not a reason for a rerun.

| Column | Meaning |
| --- | --- |
| `runRoot`, `round`, `cap` | The pair's run folder, round and inbox cap. |
| `cb1Seq`, `cb2Seq` | The runs' `seq` in `session-arms.csv`. |
| `cb1MsPerWalSync`, `cb2MsPerWalSync`, `relativeGap` | Milliseconds per WAL sync of both runs and `\|cb2 - cb1\| / min(cb1, cb2)`. |
| `status`, `detail` | `clean`, or the first that applies of `missing-partner` (detail: the missing side), `failed-run` (the failed side), `disturbed` (side and `disturbedReason`), `null-msPerWalSync` and `gap>15%`. |
| `signOfcb2Minuscb1MsPerWalSync` | 1 when the 2-batch run's syncs were slower, -1 when faster, 0 when equal; empty without both values. |
| `cb1FirstHandlerP99Ms`, `cb2FirstHandlerP99Ms` | `firstHandlerP99Ms` of both runs. |
| `cb1WorstHalfP99Ms`, `cb2WorstHalfP99Ms` | The larger of `firstHalfP99Ms` and `secondHalfP99Ms` of both runs. |
| `cb1FirstHandlerPerSecond`, `cb2FirstHandlerPerSecond` | `firstHandlerPerSecond` of both runs. |
| `cb1OfferToCommitP99Ms`, `cb2OfferToCommitP99Ms` | `offerToCommitP99Ms` of both runs. |
| `cb2Dropped`, `cb2Screen` | Dropped offers and `sustainableScreen` of the 2-batch run. |

The console and `session-summary.txt` add one line per cap, marked as this session only: the number of clean pairs, and in how many of them 2 batches had the lower `firstHandlerP99Ms` (a tie is not a win).

### The InboxGroups phase

`InboxGroups` is not in the default list. It runs the Ladder's arm at 3,000 events/s (`-InMemoryRate` under `-InMemory`) in six arms per round, shuffled: about 50 minutes for the default 5 rounds of 60 s. All arms except `row-inserts` use `--inbox-business-mode per-group`.

| Arm | Difference from `control` (8 workers, groups of up to 4) | Question |
| --- | --- | --- |
| `row-inserts` | One business insert per message | How much of the grouped result was the harness's own round trips? |
| `cap16` | Groups of up to 16 | Does a higher limit alone make larger groups? |
| `workers4-cap16` | 4 workers, groups of up to 16 | Do fewer workers fill larger groups and save durable commits? |
| `workers4-cap16-linger10` | The same, and a worker waits up to 10 ms to fill its group | Is that wait worth the commits it saves? |
| `order-lines` | The payload is `order-lines.txt`, 8,000 B of order lines that PostgreSQL stores in 3,030 B with pglz and 3,274 B with lz4 | How much of the disk load is the incompressible fixture? |

Judge an arm against the control in three steps. The option worked if `writeTransactions` per delivered entry is at least 25% lower at the median. It helped if `producerTransactionMeanMs` is lower in at least 4 of 5 rounds and in total no more offers are dropped. It did no harm if p99 is under 100 ms in at least as many rounds. Do not count raw `writeTransactions`, which also fall when offers are dropped, and do not judge by p99 alone: on 2026-12-07 the time per sync varied about twofold between runs. If one of the first two steps fails, the result is no advice; if the third fails, the option is rejected. Five rounds on that disk find a gain of 1 ms in the mean producer transaction in 48 to 87% of cases and one of 0.2 ms in 24 to 33% (`benchmarks/Experiments/e23-rule-check`), so "no advice" does not mean "no gain".

### The Readiness phase

`Readiness` is not in the default list either. It runs the control (4 dispatcher batches, inbox groups of up to 4) at 1,500 events/s once per round, `-Rounds` rounds, through `run-matrix.ps1`. It asks whether the host's run-to-run noise lets DispatchCheck's sync-cost rule find clean pairs at all, before the counted gate runs. Its rows are diagnostics (`diagnostic = True`), not results. Run it as `-Phase Preflight,Readiness -Rounds 12`, about 14 to 18 minutes.

The verdict rule, fixed before any Readiness run: the runs are ordered by `seq` and paired 1-2, 3-4 and so on. A failed or disturbed run keeps its slot; the runs are never paired again around it, and an unpaired last run is ignored. A pair is clean only when both runs passed, neither is disturbed, both have `msPerWalSync` and `|a - b| / min(a, b) <= 0.15`, the gate's rule and denominator. The script prints each pair's gap and status, then `GO` when all of the first 6 pairs are clean and `NO-GO` when any of them is not; with fewer than 6 pairs, all clean, it prints `NO VERDICT (needs -Rounds >= 12)`. The lines are repeated in `session-summary.txt`. `-PlanOnly` evaluates nothing.

When each pair is clean with probability p, independently, GO has probability p^6: about 1.6 % at p = 0.5, 4.7 % at 0.6 and 33 % at 0.83. The phase assumes that the noise of the 4-batch arm stands for the noise of the 1- and 2-batch arms at both caps.

GO means that the noise floor allows clean pairs, not that the gate will get 5 clean pairs. Readiness pairs adjacent runs, which is optimistic against the gate, whose `cb1` and `cb2` runs of a round lie further apart in the shuffled order, and identical arms cannot show a systematic difference between 1 and 2 batches. On 2026-12-07 all five `cb1` and `cb2` pairs of the Dispatch phase at 1,500 events/s differed by more than 15 % (16.5, 32.2, 22.2, 81.4 and 27.4 %), and the sign of (cb2 - cb1) `msPerWalSync` was mixed: lower in rounds 1, 4 and 5, higher in rounds 2 and 3. No arm effect is visible there.

A GO counts only when the gate run's `preflight.txt` shows the same boot id and mount options as the Readiness run's; a different boot id means WSL was restarted in between. The gate run therefore includes the `Preflight` phase too. On Linux `preflight.txt` records `/proc/sys/kernel/random/boot_id`, `findmnt -no SOURCE,OPTIONS /`, `findmnt -no SOURCE,FSTYPE,OPTIONS -T` on Docker's root directory and `lsblk -D`; a missing tool or a failure writes one line and the preflight goes on. On Windows it writes one "not applicable" line.

Optional steps before Readiness, by hand in the distro: `sudo fstrim -v /` trims the free blocks of the root file system, and `sudo mount -o remount,nodiscard /` turns online discard off until `sudo mount -o remount,discard /` or `wsl --shutdown`. The root mount of 2026-12-07 had `discard`. Whether WSL accepts the remount of its root is not yet tested, and discard as the cause of the slow syncs is a hypothesis.

### The in-memory comparison mode

`-InMemory` runs the comparison phases, `Dispatch`, `Producer`, `Topology`, `Tuning` and `Kafka`, with PostgreSQL and RabbitMQ in memory. On disk the sync cost (about 0.75 against 1.0 ms and more per sync) hides small code differences: on 2026-12-07 the `cb1` and `cb2` arms and the 16 topology and tuning arms stayed inside the noise, while the tmpfs server met 3,000 events/s in 5 of 5 runs at a p99 of 8 ms. In-memory runs compare code variants with each other; a winner gets a short confirmation on disk afterwards.

Name the phases in `-Phase`; `-InMemory` with `Ladder`, `DiskProof`, `MemoryLadder`, `DispatchCheck` or `Readiness` stops at the start, because those phases choose their own server or must run on disk. The default phase list contains `Ladder` and `DiskProof`, so `-InMemory` alone stops too.

```powershell
pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Preflight,Dispatch,Producer,Topology,Tuning,Kafka -InMemory -InMemoryRate 6000 -PlanOnly
```

With a fresh server per run, the PostgreSQL tmpfs and container limit are sized from the phase's largest cohort. They are 10 GiB and 12 GiB through 360,000 events, and 12 GiB and 14 GiB above that. Kafka uses 6 GiB and 8 GiB through 180,000 events. The shared-server option keeps the 12 GiB tmpfs, 14 GiB container limit and 4 GB WAL target for the whole phase. A fresh server uses a 16 GB WAL target. RabbitMQ is recreated once with the in-memory override, and Kafka is stopped unless its phase is selected.

After recreating PostgreSQL and settling it with an ANALYZE, CHECKPOINT and 2 s pause, the runner checks the Docker VM's available memory against the remaining container budgets and 3 GiB for the harness. RabbitMQ normally budgets 2 GiB and keeps its 6 GiB container limit. A missing usage reading or usage at the 2 GiB budget prompts the check to use the full limit. Kafka budgets 1 GiB while running. The check logs available and required memory plus the runner's working set. A fresh-server memory refusal fails the individual arm and the session continues. The shared-server mode checks once per phase and stops if the previous phase left the tmpfs over 75% full. The last phase also gets a capacity check. The session attempts to restore the ordinary services at exit and reports any restoration failure. To recover manually, run `docker compose -f benchmarks/compose.yml up -d --force-recreate --wait pg rabbit kafka` from the repository root. Clear any `OUTBOX_COMPARISON_*` endpoint overrides before a live session so direct and matrix arms use the same local services. In-memory matrix manifests and rows carry `in-memory-diagnostic`. In-memory and per-case setup series are excluded from `-ResumeFrom`.

On Linux with CPU pressure metrics available, the runner checks startup pressure after starting the ordinary services and before switching to in-memory servers. It waits up to 120 seconds for the 10-second CPU pressure average to drop below 1.0%. Each result carries its binary snapshot's source commit and the session CSV records the producer count and batch size.

Use the short pilot to exercise a phase transition before a full run. It runs one 10-second Dispatch arm and one 2,000-message burst each for Confluent and Dekaf through the same memory checks.

~~~powershell
pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -InMemory -Pilot -PlanOnly
pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -InMemory -Pilot
~~~

The rate rule: `-InMemoryRate` (default 6000) replaces the 3,000 events/s of `Dispatch`, `Producer`, `Topology` and `Tuning`; `Dispatch` keeps its 1,500 arm, and `Kafka` keeps its own burst and 1,500 events/s shapes. Set it from the ceiling MemoryLadder found. The matrix phases run 8 producer workers, as MemoryLadder does (`run-matrix.ps1 -Producers 8`); the `Producer` phase varies the count itself and keeps its arms, and `Kafka` keeps 4.

Every in-memory row has `pgVariant = tmpfs` and `diagnostic = True`, and `session-summary.txt` opens with a line saying that these runs compare variants and are never production rates.

Known limit: a variant whose gain is fewer commits or fewer WAL syncs, such as claim-with-save or inbox grouping, shows less or nothing in memory; judge those on disk.

Not yet tested, with `-SharedServer`: whether the 12 GB tmpfs holds a whole phase between recreates (`Tuning` runs 48 arms on one server). Each run drops its database, so the guard is the WAL limit: at 6,000 events/s about 60 MB/s of WAL means a checkpoint about every minute, cheap on tmpfs, and WAL of 4 to 5 GB plus one run's rows (about 3 GB) stays under 75 % of 12 GB. The `df` check runs only between phases and stops the next phase; it does not guard against a phase overflowing. Also not yet tested: whether PostgreSQL's 14 GB, RabbitMQ's 6 GB and Kafka fit the 31 GB VM together, which the memory check guards.

### A server with a fixed sync cost (idea 17)

The tmpfs server makes a WAL sync free, so it hides any gain from fewer syncs. `benchmarks/compose.syncdelay.yml`, loaded after `compose.tmpfs.yml`, gives every WAL sync a fixed cost instead. It preloads a small library that replaces `fdatasync()` with a sleep. `benchmarks/build-syncdelay.sh <microseconds> <output.so>` builds it with `as` and `ld`; E21 uses the same script. Linux on x86-64 only.

This runs the control of the [ideas page](../../docs/performance/performance-ideas-2026-12-22.md#17-a-test-server-with-a-fixed-sync-cost) for five rounds with a sleep of 1,000 µs, about 12 minutes. Start it in the repository root of the Linux host.

```powershell
bash benchmarks/build-syncdelay.sh 1000 "$PWD/artifacts/syncdelay-1000.so"
$env:SYNC_DELAY_SO = "$PWD/artifacts/syncdelay-1000.so"   # an absolute path; Compose refuses the file without it
$env:DOTNET_gcServer = '1'
$env:PG_TRACK_WAL_IO_TIMING = 'on'
$compose = '-f', "$PWD/benchmarks/compose.yml", '-f', "$PWD/benchmarks/compose.tmpfs.yml", '-f', "$PWD/benchmarks/compose.syncdelay.yml"
$fresh = {
    docker compose @compose up -d --force-recreate --wait pg
    do { Start-Sleep 1; docker exec outbox-comparisons-pg pg_isready -h 127.0.0.1 } while ($LASTEXITCODE)
    docker exec outbox-comparisons-pg vacuumdb -U postgres --all --analyze-only --quiet
    docker exec outbox-comparisons-pg psql -U postgres -c CHECKPOINT
    Start-Sleep 2
}
& $fresh
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 3000 -InboxWorkers 8 -InboxCap 4 -DispatcherBatches 4 -ProducerBatch 5 -WindowSeconds 60 -P99BudgetMs 100 -Rounds 5 -BeforeEachCase $fresh -InMemoryDiagnostic
docker compose -f benchmarks/compose.yml up -d --force-recreate --wait pg   # back to the ordinary server
```

The decision is the gap between the highest and the lowest `producerTransactionMeanMs` of the five rounds; the ideas page gives the thresholds.

Check the sync time before you use the numbers: `pg_stat_wal` should show `wal_sync_time / wal_sync` a little above the set time. On 2026-12-23 a sleep of 1,000 µs gave 1.13 ms per sync on a busy host, and `pg_test_fsync` reported 1,179 µs per `fdatasync`; without the library both were near zero.

Limits:

- The rows of `summary.csv` carry `executionEvidence = in-memory-diagnostic`; nothing in them records the sleep. Name the sleep in the result.
- Only `fdatasync()` sleeps. With `wal_sync_method` set to `open_datasync` or `fsync` there is no delay. Data files use `fsync()`, which stays free in memory.
- It ranks options for a disk with that sync time and unlimited bandwidth. It does not show how a real disk stalls, how its sync time varies or what a checkpoint costs on it.
- The sleep is a minimum: the kernel adds its timer slack, and more on a busy host.
- `LD_PRELOAD` reaches every process in the container, `initdb` and `docker exec` commands included. Only their `fdatasync()` calls change.

### Statements, producer transactions and dispatcher batch sizes

Every run creates `pg_stat_statements` in its own database right after creating it (the library is already in `shared_preload_libraries`), resets that database's entries at the start of the measured window and reads them after the PostgreSQL counters at its end, all through the run's own connections. With `--output`, the result is a `*.statements.csv` file beside the run's JSON: `queryId`, `query`, `calls`, `rows`, `totalExecMs` and `meanExecMs` per statement, quoted as RFC 4180 describes (the query text keeps its commas, quotes and line breaks). The harness's own reconciliation and counter queries after the load are in the file too. After writing the file the run resets its database's entries again, because the view keeps a fixed number of entries across runs; when that reset fails, `statementsNote` says so and the file stays. When the extension cannot be created or reset, for example under a connection string without superuser rights, the run goes on without the file and the report's `statementsNote` says why. The view also keeps the entries of dropped databases across server restarts, because `pg_stat_statements.save` is on by default; `run-quiet-session.ps1` therefore clears the whole view once, right after starting the services.

The report also carries:

| Field | Meaning |
| --- | --- |
| `producerTransactionMs`, `producerTransactionMeanMs` | Percentiles and mean of the producer transaction time, from opening the unit of work to its commit, with one sample per transaction. Admitted events are grouped by their insert start and commit time; the last transaction of the measured cohort may be partial. |
| `dispatchBatchSizes` | Rows per claimed dispatcher batch inside the measured window, which ends once every admitted message settled, before the replay probes: `batches`, `rows`, `meanRows` and a `histogram` of `size` and `count`. It listens to the `outbox.messages_acquired` counter and locks its histogram during each enabled callback. Compare runs with the same instrumentation. That counter skips empty claims, so idle polls do not appear, and it also counts claims of the retry lane. |
| `inboxMetrics` | The library's inbox instruments over the same window: `attempts` (values of `inbox.handler_duration`, one per attempt that started its handler, failed ones included), `messagesProcessed` (`inbox.messages_processed`) and `meanGroup` (their quotient, which equals `inboxMeanGroup` when no delivery was a duplicate and every claim succeeded). It locks during each callback. `inbox.message_age_at_handler` is not reported: closed-loop runs and the warm-up make every message id before the run, so that age would grow with the run's length and say nothing about the delay. Paced runs give each event its id when its request is admitted (`--event-ids admitted`, the default; `upfront` keeps the old ids for a control run), so the dispatcher works with ids of normal age (Q7, Q22). Both modes add each measured event to the harness's payload-check map when its request is admitted, so they differ only in where the id comes from. The harness's own allocation per event (with `admitted` also the event record that carries the new id) is part of the process figures such as `cpu.allocatedBytes`. |

`summary.csv` and `session-arms.csv` add `producerTransactionMeanMs`, `producerTransactionP99Ms`, `meanDispatchBatchSize` and `offerToCommitP99Ms` (the p99 of `scheduledToProducerCommitMs`, from the scheduled offer to the producer commit). The cells stay empty when the report lacks the field: on burst arms for `offerToCommitP99Ms`, and for any field missing from an older report. `summary.csv` also has `firstHandlerSecondP99LowerQuartileMs` and, on paced arms, `slowSeconds` (below), from the report's `stall` section. `session-arms.csv` also records `pgVariant`, the server the run used: `ordinary`, `tmpfs` or `bigbuffers`. `seq` orders arms across the session. `startedUtc` is recorded before per-arm setup, so a failed recreate still has a sequence number and a start timestamp. Matrix times come from the `manifest.json` beside each `summary.csv`. Other arms record completion when the harness process returns, so a setup failure can leave `completedUtc` empty. Benchmark window durations come from the per-arm reports.

`firstHandlerSecondP99LowerQuartileMs` is the lower quartile, by nearest rank, of the per-second commit-to-entry p99 in the report's `stall.timeline`. On the disk host, which has slow stretches of about 30 s, it is steadier than the p99 over all messages. It was chosen after seeing the session of 2026-12-07, and the session of 2026-12-09 confirmed it (`benchmarks/Experiments/e23-rule-check`). There a constant gain of 5 ms, taken off recorded rounds of one arm rather than measured between two real arms, made that arm lower in at least 4 of 5 rounds in 100% of draws from the 41 equal rounds of 2026-12-07 and in 85% from the 12 equal rounds of 2026-12-09 at 1,500 events/s; the p99 over all messages was lower in 38% and 48%. At no gain the 4-of-5 rule raises a false alarm in 6 of 32 orderings, about 19%, for any figure. The figure describes only the seconds in which the disk was healthy, an arm that writes more may cause the slow state, and with most seconds slow it describes the slow state too. An arm therefore wins on it only if it is lower in at least 4 of 5 rounds, its overall p99 (`firstHandlerP99Ms`) and its number of slow seconds (`slowSeconds`) are not higher at the median of the rounds, and in total no more offers are dropped. That whole rule found the same 5 ms gain in only 28% and 35% of draws, and about as often at 10 ms, because a gain in this figure does not change the slow seconds or the drops; at no gain it passed in 8% and 11%. So "no win" does not mean "no gain". A slow second is a second of the timeline whose scheduled-to-commit p99 is above `stall.stallP99BudgetMs` (`--stall-p99-ms`, default 25; reports older than that option have no budget, and 25 is used for them); the equal rounds of 2026-12-07 had 3 to 45 of them. Only the phases that run through `run-matrix.ps1` (Ladder, Dispatch, Topology, Tuning, DispatchCheck and Readiness) write `summary.csv`. `session-arms.csv` does not carry these columns, so for Producer, DiskProof, InboxGroups, Kafka and MemoryLadder arms take them from the raw reports with `figures()` in `benchmarks/Experiments/e23-rule-check/check.py`.

## The quiet run

`bash benchmarks/quiet-run.sh` is one command for a quiet Linux machine or the tuned WSL2 distro. It measures everything today's code can measure and is left alone until it ends. `--plan` prints the phases, the counts and the calculated duration (just under four hours) and measures nothing. `--step4` runs [the pairs with and without the outbox](#the-pairs-with-and-without-the-outbox---step4) instead. `--smoke` runs every phase with tiny sizes in some minutes, only to show that all of it works. Only one session runs at a time on a Docker daemon: a second start of the same home, full or smoke, finds the lock `~/.cache/outbox-quiet-run.lock` held, and a session of another home, user or distro finds the container `qr-lock`. That container is created and never started; it and the services carry the session's random token as label `outbox-quiet-run.token`, and the lock file holds the same token. Containers with these names and another token belong to somebody else: the script exits with 3, touches nothing and prints the `docker rm -f -v ...` and `compose down` command to remove them by hand. Those with the token of the lock file are left over from an earlier session of this home and are removed. On WSL2, turn off sleep on the Windows side, keep the terminal open and close heavy Windows programs before you leave a full run alone: the script cannot hold Windows awake from inside WSL, and its quiet check sees only the load inside WSL.

- Before a full run it checks that the machine is quiet: no running container but its own, the CPUs at most 5% busy over a minute (`QR_MAX_BUSY_PERCENT`), and no `dotnet build` or `dotnet test` process and no harness process (`Outbox.EndToEnd.dll`, `Outbox.Comparisons.dll`), such as a step a killed session left running. If not, it names what it found, with the process ids, and exits before it writes any result. A `docker ps` that fails counts as a problem too, because then nothing was checked. It never stops anything of somebody else. `--smoke` only warns. A full run also stops with exit 3 when the load stays above the limit for ten minutes after the build; a smoke run only warns. Each end-to-end and framework run records the containers of others and build processes seen before and after it in the `notes` column, or `docker ps failed` when it could not look, and the summary calls such a run disturbed; it is not a failure.
- It starts its own services (`benchmarks/quiet-run.compose.yml`, project `outbox-quiet-run`, containers `qr-pg`, `qr-r1` to `qr-r3`, ports 26432 and 26672 below the Linux ephemeral range, its own volumes): PostgreSQL 17.11 with `benchmarks/postgresql.conf`, `checkpoint_timeout` 5 min and checkpoints in the server log, and RabbitMQ 4.4 as a cluster of three nodes on the same machine and disk, reached through `qr-r1`. At the end, also after an error or Ctrl+C, it removes only those, and `qr-lock` with `docker rm -f -v`, because its image declares a volume that a plain `docker rm` would leave behind. Ctrl+C ends the running step at once (SIGTERM, and SIGKILL after 10 s), records it, writes the summary and removes the services; a second Ctrl+C does not cut that removal short. Ctrl+C while `qr-lock` is being created leaves no lock: the script asks the daemon for up to 4 s whether a container with its token exists. Each step runs in its own process group, so its children end with it; the time limits inside a step use `timeout --foreground`, which stays in that group. Docker must answer `docker info` within 60 s; PostgreSQL must answer within 3 min, the cluster must form within 3 min and the RabbitMQ login of the comparisons must work within 2 min. These limits are deadlines in seconds, and each attempt has a limit of 10 s, so a `docker exec` that hangs cannot stretch them. Each framework process may take three times its calculated time plus 5 minutes; then it is ended, recorded with exit 124 (137 when it had to be killed), and the session goes on. Before each framework process the script drops and creates the comparison database and the RabbitMQ vhost; a step of that reset that fails, also a `list_vhosts` that fails, records the run as `reset-failed` with `frameworks/<name>.reset.log`, skips it and goes on. A CHECKPOINT that fails before a run is written to `notes` and makes the run disturbed.
- It builds everything first, without build servers, so it has no build server of its own to shut down, and waits for the load to fall. A comparisons build that fails is not run, and its rows are recorded as failed.
- Phases: facts and `pg_test_fsync` on the volume that holds `pg_wal`; `--check-counters`, `--check-event-ids` and `--check-allocations`; the checkpoint pilot of Q22 (500/s, 1 event per commit, 8 KB, quorum queue, poll 5 s, 12 minutes, judged in 60 s windows); first one control run with `--event-ids upfront`, then the sparse and steady cells of Q21 in turns, with two sparse runs `sparse-poll1-<i>` that poll every 1 s (one in a smoke run), and a short pair with a classic queue; capacity at 3,000/s with 5 events per commit; and `benchmarks/Outbox.Comparisons` built against Wolverine 6.59.1 and 7.4.3, each build in its own processes, in six rounds with alternating order and five samples a cell. A CHECKPOINT and a reading of CPU steal come before each run, another steal reading after it. A full run has 19 end-to-end runs and takes about 238 minutes. Every end-to-end run uses `--separate-connection 1`, so figures from before 2026-12-28 used one shared connection and do not compare directly. On WSL2 the steal counter of `/proc/stat` never moves, so the summary says that steal is not measurable there, and only when the machine is WSL2 and the counter never moved; on other Linux a 0 shows as 0.00%. Any 10 s interval of the sampler that overlaps the run, also the first and the last, with steal at 1% or more marks the run disturbed; a run that no interval covers is named in the summary. Load on the Windows host is not detected.
- Results go to `$RESULTS`, by default `~/results/quiet-<UTC time>`: `runs.tsv` (one line per run with its exit code, which can also read `build-failed` or `reset-failed`; the facts `postgres-settings` and `pg_test_fsync` have a line too, `/proc/stat` before and after, and a last column `notes`), `stat-samples.tsv` (the time and the cpu line of `/proc/stat` every 10 s), every raw report and log, `preflight.txt` (the facts that benchmark-rules.md asks to keep with the results), `facts/`, `pg.log`, `lock.log`, `planned.txt`, `session.json` (with the final exit code) and `summary.md`. A failed run is recorded and the rest goes on. The summary of a session that did not finish says so first and lists the planned runs that did not take place.
- Exit codes: 0 when every recorded run passed; 2 for wrong arguments, a missing tool (`docker`, `dotnet`, `python3`, `git`, `flock`, `timeout`), Docker that does not answer, or a `$RESULTS` that already holds files; 3 for the lock, names of another session on the daemon, a machine that is not quiet at the start, or load still high ten minutes after the build (full run); 4 when the services did not start or were not ready in time; 5 when the build of Outbox.EndToEnd failed; 7 when the pilot of a `--step4` session did not hold; 8 when a verdict of a full `--step4` session failed or is undecided, or when a control stopped it before the series (8 also wins over 6; a smoke run never ends with 7 or 8); 6 when the session ran to its end but a run (also one ended at its time limit), the counter check, a reset, a comparisons build, `pg_test_fsync`, the PostgreSQL settings query, the summary or the removal of the services failed; 130 after an interruption.

`benchmarks/quiet_run.py` reads the folder and writes `summary.md`, and `benchmarks/test_quiet_run.py` tests every judgement in it (`python3 -m unittest test_quiet_run` in `benchmarks/`). `quiet_run.py summary` exits 3 when a run with exit 0 left a missing or damaged file, and 4 when a verdict of a full `--step4` session did not pass; the summary is still written, both are listed under Failed or disturbed, and the shell turns them into exit 6 and 8. The summary says what each figure may decide. The framework table keeps only processes with exit 0, the requested Wolverine loaded and the full sample count, and lists every other process with its reasons; processes with steal or notes are left out of the ratios. Medians and ratios use only the rounds both builds have, shown in the column `both`; each ratio by round names its round, and when the paired rounds do not hold each build order equally often the summary says so, because the order can tilt a ratio. Without `--step4` it does not measure the promise of at most 30 ms extra, because these runs have no pairs with a direct arm. The framework rows run in one process and do not do equal work, so they are a lead for step 7 and not its verdict. Their broker rows use classic queues, the end-to-end rows quorum queues. The pilot counts a dropped event as a broken window, and blames the checkpoint only when the windows without one held. A bad window that begins within 30 s after a normal checkpoint ended, with no checkpoint in it, leaves the pilot undecided, because the checkpoint's tail may lie in it; any other bad window without a checkpoint reads `missed without a checkpoint`, and the pilot does not hold; the summary never names a cause for a bad window that it cannot know. Checkpoints are counted apart and do not void a run.

### The pairs with and without the outbox (`--step4`)

`bash benchmarks/quiet-run.sh --step4` runs the series of Q21 to Q23 in place of the phases after the counter checks, with the same services, checks and results folder. `--step4 --plan` prints it and its calculated duration, about 9.9 hours; `--step4 --smoke` runs every part with tiny sizes. The order: the pilot, and a direct run of the same length; the same build against itself in eight pairs a cell, a pair with a planted delay of 35 ms, and a run whose producer stands still for 1.5 s; ten pairs in the sparse and ten in the steady cell, then two in each on classic queues; two sparse runs with a poll of 1 s (`sparse-poll1-<i>`); two pairs in each cell whose full arm has the EF Core inbox; ten allocation pairs; capacity; and the soak of 30 minutes with cleanup. A full session stops with exit 7 before the pairs when the pilot does not hold, also when only windows without a checkpoint broke a limit, and with exit 8 before the series when one of the same-build or planted controls does not pass, because the series would then prove nothing. In a smoke run the verdicts are informative and stop nothing. The broker outages (`framework_comparison.py outage`), the other edge runs and a second soak with other vacuum settings are not in it. `bash benchmarks/full-benchmark.sh` runs this session, the outages and the comparison with each framework one after the other.

A run of a pair is named `<group>-p<number>-<arm>`. Odd pairs run the first arm first, even pairs the second. `summary.md` lists every attempted pair with its difference and gives each group its verdict:

| Group | Difference | Verdict |
|---|---|---|
| `series-sparse`, `series-steady` | full minus direct, mean from the scheduled arrival to the consumer's business commit | mean + 1.833 × standard deviation / √10 at most 30 ms over ten valid pairs, and no full run over a 100 ms limit, with a dropped event or with a lost or doubled effect. A direct run that dropped events, waited longer than 100 ms before the commit at p99 or fell behind fails the series too, because its mean would hide the cost of the outbox. Only its time from commit to handler has no limit. Without steal samples over the whole run, or without the counters of foreign database activity, the series does not count. 20 ms is reported as met or not met. |
| `same-sparse`, `same-steady` | b minus a, the same build | mean ± 2.365 × standard deviation / √8 within 5 ms of 0, four pairs in each order, and no run that broke a limit of the series; the means of both orders are shown |
| `planted-sparse` | b minus a, b with a delay of 35 ms | 25 to 45 ms |
| `planted-stall` | one run | it must report dropped events |
| `memory-steady` | bytes per effect, full minus direct, with a fixed number of GC heaps | mean of ten valid pairs at most 10,000 bytes; it does not decide the latency |
| `soak` | one run | the limits of a full run, at least one cleanup, and no cleanup with an error; the duplicate deliveries are shown |
| `classic-*`, `ef-*`, and the pilot with its direct run | as the series | none, published only |

The reasons to void a pair are fixed before the series:

- another client or writes in another database on the server (`otherClients`, `otherDatabaseWrites`);
- CPU steal of 1% or more, over the run or in one 10 s interval;
- a harness error: a run that ended with an error, left no report, or whose `CHECKPOINT` before it failed. A full run that ended because an effect was lost, doubled, wrong or unfinished is no harness error: it fails the series. The harness marks every such end with a line `EFFECT FAILURE` in its log (`EffectFailure.cs`);
- a report whose `path` is not the one of its arm;
- in an allocation pair, a counter below what the payload check alone allocated, or a number of GC heaps that was not fixed;
- with the two ends on separate hosts, a clock uncertainty above 1 ms or without a known limit. This script uses one host.

Nothing else voids a pair, and a checkpoint never does. Containers of others and build processes are noted and listed, not a reason. A void pair is run again at the end of its group, in its own order, at most three times in a group. A series on WSL2 without its `preflight.txt` does not count.

### Long-hang isolation checks (`--hang`)

`bash benchmarks/quiet-run.sh --hang` runs the two step 6.6 RabbitMQ AMQP 0.9.1 isolation checks on both `SingleTable` and
`Split` layouts: a 10-minute hang (`hang-10m-single`, `hang-10m-split`) and a 16-minute hang (`hang-16m-single`,
`hang-16m-split`). `--hang --plan` prints the schedule and exits; `--hang --smoke` runs shortened hangs for wiring checks.
`bash benchmarks/full-benchmark.sh hang` invokes the same phase by name.

- Each run uses `--destination-timeout-ms 1000`, 10% hanging events (`--hang-share-percent 10`), 10 s of load before stopping
  `qr-r3`, and 30 s of load after restarting `qr-r3`, draining until every hanging event commits and settles in the inbox.
- The healthy 3-member quorum queue is led on `qr-r1` (`x-queue-leader-locator=client-local`); the hanging 2-member quorum
  queue is declared through `qr-r3` (`OUTBOX_COMPARISON_HANG_AMQP`, port `26674`, `QR_AMQP_R3_PORT`) so stopping `qr-r3`
  removes its majority without disturbing healthy queues.
- Defaults are `QR_HANG_RATE=500` events/s and `QR_WARMUP=10000` (200 in `--smoke`). On a shared host, set `QR_SHARED_HOST=1`
  (accepted only with `--hang`) to judge correctness counts while leaving the 100 ms healthy p99 limit undecided for a quiet
  Linux machine.
- In a full `--hang` session, `quiet_run.py summary` requires all four cases, the `500/s` / `8192 B` / full-duration profile,
  and `preflight.txt` on WSL2; it exits 4 (mapped to shell exit 8) if any case is missing, any correctness check fails, or (on
  a quiet host) the 10-minute healthy commit-to-handler p99 verdict is not `pass`.

Wolverine 7.4.3 compiles without a source change but brings Npgsql 11.0.0 (through Weasel 10), while this library is built against Npgsql 10.0.3. This library's rows, `PrinczArray` in the producer lane and `PrinczDispatcher-p16` in the broker lane, run in both builds and are the controls. The broker row runs in a process of its own, so a failure there does not take the other broker rows with it; it counts like every other failure, and MassTransit then stands in as the control. The rows run on Npgsql 11 in the Wolverine 7 build, so every w7 / w6 ratio, the control's too, measures Wolverine 7 together with Npgsql 11. The summary prints both loaded versions and leaves out a process whose loaded Wolverine is not the one it was built for. Other differences at run time, found on 2026-12-28:

- `Wolverine-native-pass` sets `OutboxStaleTime` to zero. Wolverine 7 (GH-6562) derives `InlineSendTimeout` from it as half of that, zero, and refuses to start. The Wolverine 7 build (constant `WOLVERINE7`) sets `InlineSendTimeout` to null, no timeout; the row sends nothing inline, so its work stays as it was.
- `OutboxStaleTime` defaults to one hour outside `ServerlessWithOutbox` since 7.0 (GH-5519), where 6.x had none, and to 60 s under it. The rows keep each version's default, so `Wolverine-native` runs 7's default.
- The schema of `wolverine_outgoing_envelopes` is the same. Version 7 adds `wolverine_deduplicated_responses` and `wolverine_deduplication_hashed`, and columns to `wolverine_dead_letters`, `wolverine_incoming_envelopes` and `wolverine_nodes`. The script gives each process a fresh database, so neither build meets the other's schema.

## Run a single arm

```powershell
docker compose -f benchmarks/compose.yml up -d --wait pg rabbit kafka nats
dotnet run -c Release --project benchmarks/Outbox.EndToEnd -- --broker rabbitmq --bytes 8192 --messages 20000 --warmup 500 --consumers 8 --inbox-batch 16 --concurrent-batches 4 --producer-batch 10 --offered-rate 3000 --output result.json
```

| Options | Comparison |
| --- | --- |
| `--broker rabbitmq\|rabbitmq-amqp10\|kafka\|kafka-dekaf\|jetstream` | RabbitMQ 0.9.1 and AMQP 1.0 share the RabbitMQ receiver. Confluent and Dekaf pair with the same Confluent Kafka receiver. JetStream uses a file stream, a durable pull consumer, and an explicit acknowledgement reply after inbox commit. |
| `--rabbit-queue classic\|quorum`, `--channels N`, `--separate-connection 0\|1`, `--prefetch N` | Queue and flow-control settings. Channel count and shared publisher connection apply to the 0.9.1 sender. One-node classic and quorum are screening configurations. |
| `--kafka-partitions N`, `--kafka-replicas N`, `--kafka-ordered 0\|1`, `--kafka-linger-ms N`, `--kafka-flush 0\|1` | Kafka producer and consumer settings. Ordered mode processes one partition's deliveries serially across inbox transactions. The harness directly assigns the isolated topic's partitions. |
| `--kafka-commit-every N`, `--kafka-commit-ms N` | With a positive count, commit the safe offset frontier when the count is met or its oldest durable inbox commit reaches the age threshold. A poll can advance only after its inbox work succeeds. The age threshold governs when to send the commit, and broker confirmation can take longer. The default count of zero commits each successful polled group. |
| `--jetstream-replicas N` | Number of file-stream replicas. Use a cluster with enough JetStream servers for values above one. |
| `--inbox npgsql\|ef\|ef-pooled\|ef-raw\|ef-pooled-raw\|ef-empty\|ef-pooled-empty` | Direct Npgsql raw SQL or an EF scope per delivery group. EF variants use tracked, SQL or no business writes; see [paired EF inbox measurements](#paired-ef-inbox-measurements). |
| `--inbox-lock-timeout-ms N`, `--inbox-batch N`, `--consumers N` | Inbox claim timeout, transaction cap, and worker count. Kafka worker count also bounds poll-group width. |
| `--inbox-linger-ms N` | RabbitMQ and JetStream: after its first delivery, an inbox worker waits up to N ms for more until it has `--inbox-batch`. The default 0 takes only what is queued at that instant, so group size, and with it commits per message, follows runtime timing. Kafka groups by poll. |
| `--inbox-business-mode per-message\|per-group` | How an inbox group with a SQL handler writes its business rows. `per-message`, the default, sends one insert per message, so a group of N makes N + 2 round trips. `per-group` sends one set-based insert, 3 round trips for any N. EF with tracked rows always saves a group in one batch. Compare grouped arms only within one mode. |
| `--outbox-layout single\|split`, `--outbox-writer array\|batch\|copy` | Producer and dispatcher PostgreSQL controls. Every writer runs the same business insert in its unit of work. The `RabbitBatching` profile accepts arrays of the same options through `-OutboxLayout` and `-OutboxWriter`. |
| `--outbox-completion mark-processed\|delete-message\|delete-inline` | Retain processed rows, delete completed rows, or delete rows whose stored payload is at most 2,000 bytes. The `RabbitBatching` profile can cross all three with `-OutboxCompletion`. The report records the selected mode and reconciles the final outbox outcome. |
| `--codec json\|messagepack`, `--bytes N` | Exact encoded event length with fixed-seed payload text, measured before transport headers. Supported range is 512 B through 16 KiB. |
| `--payload-file path` | Reuse the same representative text across codec arms. The harness wraps it in its usual event envelope, validates the selected codec's encoded length, and records the actual length and fixture SHA-256. Supply either `--bytes` or `--payload-file`. |
| `--offered-rate N`, `--producer-queue N`, `--producer-batch N`, `--producers N` | Positive offered rate schedules producer transactions independently of commit completion. The queue is bounded in transactions and drops a complete offered group when full. Rate zero is a closed-loop burst. `--producer-queue-ms N` instead sizes the queue to hold N ms of offered groups (rate × N / 1000 / producer batch), so its stall tolerance does not shrink as the rate rises. |
| `--producer-business-mode per-message\|per-operation` | `per-message` writes a producer business row per event. `per-operation` writes one business row for the transaction and commits it with all events in that transaction. |
| `--publish-parallelism N`, `--concurrent-batches N`, `--batch-size N`, `--batch-publish 0\|1`, `--claim-with-save 0\|1` | Dispatcher settings. |
| `--dispatch-data-source shared\|dedicated`, `--dispatch-no-reset 0\|1`, `--async-dispatch-commit 0\|1` | The default shares the PostgreSQL data source and keeps all commits synchronous. No Reset On Close and asynchronous outcome commits require the dedicated dispatcher pool. The report records its verified `synchronous_commit` value. Producer and inbox commits remain synchronous in every mode except `--async-commit 1`. |
| `--async-commit 0\|1` | Diagnostic only. Sets `synchronous_commit=off` on the producer, dispatcher and inbox connections, to show how much of a run waits for WAL flushes. The report says `postgresSynchronousCommit: "off"` and `asyncCommit: true`, `run-matrix.ps1` rejects such a report, and the session script marks the row as a diagnostic. Never quote it as a result. |
| `--commit-with-insert 0\|1` | Combine the producer outbox insert and commit on the Array or Batch writer. COPY is incompatible. |
| `--wake-mode in-process\|poll\|listen-notify\|wal`, `--poll-ms N` | Default `in-process` and 5,000 ms fallback. The LISTEN/NOTIFY producer and dispatcher use separate notifiers. WAL and poll modes leave the writer without a notifier. WAL requires a disposable PostgreSQL instance running with `wal_level=logical`, configured senders and slots, and a role with replication permission. |
| `--dispatch-trace-every N` | Sample dispatcher wakeups and batch phases using the existing activity source. Zero disables tracing. Positive values capture the first event and every Nth event in each stream, with at most 512 samples per stream. Use a separate diagnostic run. |
| `--producer-diagnostics 0\|1` | Producer stage times and a PostgreSQL wait sampler in three CSV files beside the report. Off by default. See [producer stage diagnostics](#producer-stage-diagnostics-idea-2). |
| `--p99-budget-ms N`, `--drain-timeout-seconds N`, `--run-timeout-seconds N` | Optional paced screen budget and bounded run and settlement drain. |
| `--stall-p99-ms N` | The scheduled-to-producer-commit p99 above which a paced run's `stallFlag` is set. Default 25. |
| `--durable-p99-budget-ms N` | The scheduled-to-business-commit and scheduled-to-settlement p99 budget of a paced run's `durableScreen`. Default 100. Set 0 to disable the screen. |
| `--path outbox\|direct` | `direct` is the arm without an outbox: it commits the business row, then sends with the plain client and waits for the confirm; its consumer writes the business row without an inbox marker. A crash between commit and confirm loses the event, so it is not crash-safe, and the report says so (`crashSafe`, `pathNote`). RabbitMQ 0.9.1 and `--inbox npgsql` only. |
| `--plant-delay-ms N`, `--plant-stall-ms N` | Faults of a paced run that a verdict must see: a delay before every producer commit, and all producers standing still once for N ms from the middle of the window on. |
| `--cleanup 1`, `--cleanup-interval-ms N` | Runs the cleanup service with a retention of 1 day (processed), 14 days (failed) and 16 days (inbox). The report lists the start, duration and removed rows of each cleanup, dropped partitions apart (`cleanups`), and live, committed and resident memory after a full collection before and after the window. |
| `--seed-rows N`, `--seed-lead-seconds N` | Stores N published messages with the run's payload and N inbox markers of another consumer before the run. Their age runs out evenly in the measured window. The window opens after the lead, by default 60 s and 1 s for every 1,500 rows; when seeding and warm-up take longer, the run fails. |
| `--result-rows 0` | Leaves the row per message out of the output file, for runs of a million messages. `--messages` accepts up to 5,000,000. |
| `--probe-producer-rollback 1`, `--probe-inbox-replay 1`, `--probe-broker-redelivery 1` | Deferred PostgreSQL commit failure rolls back both producer writes. Direct inbox probes cover a committed duplicate and a repeated fresh ID in one batch. The transport probe re-delivers completed work before its first settlement. Use probe runs for correctness. |
| `--destination-timeout-ms N`, `--hang-*` | RabbitMQ 0.9.1 isolation/hang checks (step 6.6); uses `OUTBOX_COMPARISON_HANG_AMQP`. |

The runner requires PostgreSQL `fsync=on` and `synchronous_commit=on`, except for `synchronous_commit` under `--async-commit 1`.
A direct single-arm run accepts `OUTBOX_COMPARISON_CONNECTION`, `OUTBOX_COMPARISON_AMQP`, `OUTBOX_COMPARISON_HANG_AMQP`,
`OUTBOX_COMPARISON_KAFKA`, and `OUTBOX_COMPARISON_NATS` for disposable infrastructure. It creates a unique database and queue,
topic, or stream and removes those resources after the run. The matrix instead pins credentials and endpoints to its local Compose
services.

## Interpret the results

- Every latency has its mean and p99.9 beside the other percentiles. `measuredFirstHalf` and `measuredSecondHalf` hold `scheduledToProducerCommit` and `scheduledToBusinessCommit` of the messages scheduled in that half. `durableScreen` applies its limit to the wait before the commit in each half too.
- `allocationCounterPlausible` is false when the process counted fewer bytes than the payload check alone allocated. .NET 10 can lose bytes when the server garbage collector reduces its number of heaps, so set `DOTNET_GCDynamicAdaptationMode=0` for a run that judges allocation. `--check-allocations` allocates a known amount and fails when the counter does not show it.
- `producerCommitToFirstHandlerMs` starts when the producer observes commit completion and ends when the corresponding business handler first enters after the inbox claim. Negative deltas can occur if the handler observes the database commit before the producer receives its reply. The report counts them and retains them in the distribution.
- `insertToFirstHandlerMs` starts just before the producer opens its unit of work. Use it alongside commit-to-entry latency when comparing a producer-side change such as `CommitWithInsert`. Both clocks stop at first handler entry.
- `handlerEntryToBusinessCommitMs` includes the handler, the inbox transaction commit, and any remaining members of the group. `insertToBusinessCommitMs` and the earlier producer, business, and settlement rates remain available for comparing historical results.
- `businessCommitToAcknowledgementMs` measures the time from the durable inbox commit to the transport's settlement boundary. The CSV exposes its p99 as `settlementP99Ms`. On Kafka the boundary is the offset commit reply, on JetStream it is the consumer acknowledgement reply, and on RabbitMQ it is acknowledgement submission.
- `dispatchTrace` records wake times and, for sampled batches, claim start and completion, publish start and completion, and the associated message IDs. Join on those IDs to compare publisher completion with per-message broker receipt. Publish completion is a batch boundary. A chained claim includes the preceding batch's outcome save.
- A traced run records `dispatchTrace.measurementStartedUtc` and its clock sampling interval. `analyze-pauses.ps1 -ReportPath <raw-json>` lists long gaps between handler entries with overlapping activity. Kafka also writes a `*.kafka-trace.json` sidecar with sampled receipt partitions and offsets and publisher success timing. The sidecar labels batch return separately from single-record confirmation.
- For paced runs, `firstBusinessHandlerMessagesPerSecond` counts first entries inside the scheduled offer window divided by its duration. Closed-loop runs report the cohort rate from first producer commit to last handler entry. The raw JSON includes scheduled starts, observed commit, broker receive and decode, handler entry, business commit, and settlement per admitted message.
- `sustainableScreen` is evaluated when a positive paced p99 budget is supplied. It requires no queue drops, at least 98% of scheduled offers and admitted commits inside the offer window, at least 98% as many first entries as commits within that window, backlog growth at most 1% of the offered rate in both halves, and p99 inside budget in both commit cohorts. Backlog counts distinct outstanding committed IDs at each cutoff. The screen verdict appears separately from execution status in the CSV. `sustainableScreenReasons` names each failed clause (empty when it passes).
- `durableScreen` is the durable capacity gate of a paced run, since `sustainableScreen` ends at handler entry. It requires no queue drops, at least 98% as many business commits (`windowBusinessCommits`) and as many settlements (`windowSettlements`) inside the offer window as producer commits there, and `scheduledToBusinessCommitMs.p99` and `scheduledToSettlementMs.p99` inside `--durable-p99-budget-ms` (`durableScreenBudgetMs`). `durableScreenReasons` names each failed clause. `businessCommitBoundary` and `settlementBoundary` describe the two clocks: the inbox processor's return after its durable commit, and the transport settlement after it.
- The `--async-commit 1` diagnostic reports transaction-return and settlement timings with `durableScreenStatus` set to `not-applicable-async-commit` and a null `durableScreen`. PostgreSQL can return before flushing the WAL.
- `measurementScope: "load+drain"` marks reports whose `cpu`, `gc` and `boxPools` figures end when the last admitted measured message settles, before the database check. Reports without the field ended after the database check; `cpuIncludingVerification`, `gcIncludingVerification` and `boxPools.deltaIncludingVerification` keep that window. `processScopes` splits the process counters into `load` (until the producer has offered and committed everything), `drain` (until the last settlement) and `verification` (the database check, which also waits for the dispatcher's outcome saves, and the optional probes).
- `payloadValidation` is the cost of the harness's own payload check, which decodes every measured delivery and compares it with the event that was sent: `calls`, `decodedBodyBytes`, `repeats` (calls for a message that was already validated), `allocatedBytes` and `allocatedBytesPerCall`. The bytes come from the allocation counter of the thread that runs the check, and the counters stop at the last admitted settlement: a check that finishes after it is not counted, even when the producer announces the admitted count later. Each check is added as a whole, so `calls` is always the number of distinct messages plus `repeats`, and `allocatedBytes` belongs to exactly those calls. For that, every check and every settlement takes one short lock after the decoding. That wait is a cost of the observer: it is in the consumers' time and, when contended, in the lock contentions of `cpu`. Incomplete reports have no `payloadValidation`. `cpu.allocatedBytes` includes the bytes of these checks, so subtract `payloadValidation.allocatedBytes` from it before attributing the rest of the process to the library, the driver or the broker client.
- `stall` holds the evidence a run mean dilutes: the longest gap between two producer commits and when it began, the expected gap at the paced rate, the longest schedule lag, and a one-second `timeline` from the start of the measured run to the last handler entry (offered, dropped, committed and entered per second, with the p99 and maximum of scheduled-to-commit for the messages scheduled in that second and of commit-to-entry for those committed in it). `stallFlag` is set when a paced run's `scheduledToProducerCommitMs.p99` is above `--stall-p99-ms`; the .NET 11 review found undisturbed runs at most 10.5 ms and disturbed ones at least 25.1 ms. Every latency summary also has `max`.
- `commitsPerMessage` is the database's commits in the measured window per admitted message, and `inboxMeanGroup` the mean inbox group of the measured cohort. `cpu` adds user and kernel CPU, JIT time and methods compiled, thread-pool work items and lock contentions over the same window as `cpuMs`; with a short `--warmup`, `jitMs` shows how much of the window's CPU is tiering.
- Failed or timed-out arms retain a nonzero exit status. With `--output`, a separate `.incomplete.json` contains observed entry latency and pending producer, handler, business commit, and settlement counts when the workload had started. Its `incompleteReason` is `workloadDeadline` when the run deadline (`--run-timeout-seconds`) or the drain deadline (`--drain-timeout-seconds`) expired, and `error` for any other failure, such as a broker or database error. `workloadDeadline` is then `{phase: "run" | "drain", seconds, settled, unfinished}`, counting the measured messages settled and not settled. `errorType` names the exception. The partial report also records the runtime and source commit when supplied.
- Controlled redelivery exercises broker-specific nack or offset rewind after a durable inbox commit. Restart, coordinator rebalance, and hardware or network failure need tests in the intended deployment topology. Single-node broker confirmations and settlements have different persistence boundaries, so compare recovery before choosing a broker.

The historical fixed-order `sweep.sh` remains available for burst checks and PostgreSQL WAL counters. The matrix is the reproducible runner for paired comparisons.

```bash
bash benchmarks/Outbox.EndToEnd/sweep.sh 2
```

`run-remaining.ps1` continues the five-round `Full`, `Rabbit` and `Kafka` matrices of 4 December 2026: it runs the arms that have no passed result under `bin/matrix` and reuses the Release binary, so start it before a rebuild. `-PlanOnly` prints what is left. The results of those matrices are in [docs/performance/e2e-matrix-results-2026-12-04.md](../../docs/performance/e2e-matrix-results-2026-12-04.md).
