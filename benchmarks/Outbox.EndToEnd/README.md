# Outbox to inbox benchmark

The producer writes a business row and an outbox event in one PostgreSQL transaction. The receiver deduplicates the delivery, enters the business handler, and commits its business row before settling the delivery. Each run reconciles the producer row, processed outbox row, inbox marker, and business effect by ID.

See the [overnight matrix results](../../docs/performance/e2e-matrix-results-2026-12-04.md) and [fixed-rate batching follow-up](../../docs/performance/e2e-paced-batching-follow-up-2026-12-04.md) for the RabbitMQ comparisons and completed Kafka retry.
The [local validation plan](../../docs/performance/e2e-local-validation-2026-12-04.md) gives Windows commands and separate confirmation criteria for throughput and latency. The [8 KiB results and chart](../../docs/performance/e2e-local-results-and-decisions-2026-12-04.md) compare the available historical runs.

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

Each `RabbitBatching` arm offers `rate × window seconds` events. It uses 8 KiB JSON events, four producer workers, and a classic queue. Change the inbox worker count with `-InboxWorkers`, for example `-InboxWorkers 4,8,16`. Each producer transaction writes one business operation and its outbox events atomically. Use `-ProducerBatch 1,3,5,10` to compare event counts per operation. The default is five. The historical `Rabbit` profile keeps its 100-event producer groups and one business row per event. The dispatcher can claim up to 100 outbox rows accumulated across several transactions. Supply `-Inbox` to compare providers with matched settings. Within each rate and round the runner shuffles the selected arms with a recorded seed.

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
| `commits` | Committed transactions of the run's database, read-only ones included. |
| `walSyncsPerSecond`, `msPerWalSync`, `commitsPerWalSync` | Derived over the loaded wall time, from the first snapshot until the host stopped. Commits per sync shows how much group commit there is. |
| `walSyncTimeRatio` | Cumulative cluster WAL sync time over the same wall time. Concurrent syncs overlap, so this is a ratio, not a share, and can exceed 1. Reports before December 2026 called it `walSyncTimeShare`. |
| `trackWalIoTiming` | The server's `track_wal_io_timing`. When it is `off`, the time columns are zero. |
| `checkpointsInWindow`, `otherClients`, `otherDatabaseWrites`, `disturbed`, `disturbedReason` | Whether something else shared the server during the window. |

A run is marked `disturbed` when a checkpoint fell inside its window, when another client backend was connected at either snapshot, or when rows changed in another database. The run's own `CREATE DATABASE` and `DROP DATABASE` lie outside the window, and its own connections do not count. The session summary leaves disturbed runs out of its medians, counts them per arm and lists each with its reason; a disturbed run does not fail the session. A timed or WAL-triggered checkpoint of the server itself would also mark a run, but with `checkpoint_timeout=30min`, `max_wal_size` of 4 or 8 GB and the forced checkpoint of every run's `DROP DATABASE`, none should fall inside a window.

The session script starts PostgreSQL with `track_wal_io_timing=on` (`PG_TRACK_WAL_IO_TIMING` in `compose.yml`) and recreates a running server that lacks it. `preflight.txt` records the setting and `pg_test_timing`, whose clock cost decides the overhead of the timing.

### The DiskProof phase

The session's last phase runs the Ladder's arm at 3,000 events/s in four arms per round: `control` on the ordinary server, `async-commit` with `--async-commit 1`, `tmpfs` with the data directory in memory (`benchmarks/compose.tmpfs.yml`) and `big-buffers` with 8 GB `shared_buffers` (`benchmarks/compose.bigbuffers.yml`). Each round recreates PostgreSQL three times and the phase always leaves the ordinary server running. The tmpfs server starts empty and the big-buffers server restarts with an empty buffer cache; the harness creates its own database for every run in any case.

These arms are diagnostics, not results. They show which disk cost limits the rate; none of them is a configuration the library runs in. The session summary lists them in a section of their own, and `session-arms.csv` marks them with `diagnostic = True`. How to read them is in `docs/performance/disk-bottleneck-diagnosis-guide.md`.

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
| `--inbox npgsql\|ef\|ef-pooled\|ef-raw` | Direct Npgsql raw SQL, a factory EF scope, a pooled EF scope, or a factory EF scope with the same raw business SQL as direct Npgsql. EF uses a separate scope per delivery group. |
| `--inbox-lock-timeout-ms N`, `--inbox-batch N`, `--consumers N` | Inbox claim timeout, transaction cap, and worker count. Kafka worker count also bounds poll-group width. |
| `--inbox-linger-ms N` | RabbitMQ and JetStream: after its first delivery, an inbox worker waits up to N ms for more until it has `--inbox-batch`. The default 0 takes only what is queued at that instant, so group size, and with it commits per message, follows runtime timing. Kafka groups by poll. |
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
| `--p99-budget-ms N`, `--drain-timeout-seconds N`, `--run-timeout-seconds N` | Optional paced screen budget and bounded run and settlement drain. |
| `--stall-p99-ms N` | The scheduled-to-producer-commit p99 above which a paced run's `stallFlag` is set. Default 25. |
| `--durable-p99-budget-ms N` | The scheduled-to-business-commit and scheduled-to-settlement p99 budget of a paced run's `durableScreen`. Default 100. Set 0 to disable the screen. |
| `--probe-producer-rollback 1`, `--probe-inbox-replay 1`, `--probe-broker-redelivery 1` | Deferred PostgreSQL commit failure rolls back both producer writes. Direct inbox probes cover a committed duplicate and a repeated fresh ID in one batch. The transport probe re-delivers completed work before its first settlement. Use probe runs for correctness. |

The runner requires PostgreSQL `fsync=on` and `synchronous_commit=on`, except for `synchronous_commit` under `--async-commit 1`. A direct single-arm run accepts `OUTBOX_COMPARISON_CONNECTION`, `OUTBOX_COMPARISON_AMQP`, `OUTBOX_COMPARISON_KAFKA`, and `OUTBOX_COMPARISON_NATS` for disposable infrastructure. It creates a unique database and queue, topic, or stream and removes those resources after the run. The matrix instead pins credentials and endpoints to its local Compose services.

## Interpret the results

- `producerCommitToFirstHandlerMs` starts when the producer observes commit completion and ends when the corresponding business handler first enters after the inbox claim. Negative deltas can occur if the handler observes the database commit before the producer receives its reply. The report counts them and retains them in the distribution.
- `insertToFirstHandlerMs` starts just before the producer opens its unit of work. Use it alongside commit-to-entry latency when comparing a producer-side change such as `CommitWithInsert`. Both clocks stop at first handler entry.
- `handlerEntryToBusinessCommitMs` includes the handler, the inbox transaction commit, and any remaining members of the group. `insertToBusinessCommitMs` and the earlier producer, business, and settlement rates remain available for comparing historical results.
- `businessCommitToAcknowledgementMs` measures the time from the durable inbox commit to the transport's settlement boundary. The CSV exposes its p99 as `settlementP99Ms`. On Kafka the boundary is the offset commit reply, on JetStream it is the consumer acknowledgement reply, and on RabbitMQ it is acknowledgement submission.
- `dispatchTrace` records wake times and, for sampled batches, claim start and completion, publish start and completion, and the associated message IDs. Join on those IDs to compare publisher completion with per-message broker receipt. Publish completion is a batch boundary. A chained claim includes the preceding batch's outcome save.
- A traced run records `dispatchTrace.measurementStartedUtc` and its clock sampling interval. `analyze-pauses.ps1 -ReportPath <raw-json>` lists long gaps between handler entries with overlapping activity. Kafka also writes a `*.kafka-trace.json` sidecar with sampled receipt partitions and offsets and publisher success timing. The sidecar labels batch return separately from single-record confirmation.
- For paced runs, `firstBusinessHandlerMessagesPerSecond` counts first entries inside the scheduled offer window divided by its duration. Closed-loop runs report the cohort rate from first producer commit to last handler entry. The raw JSON includes scheduled starts, observed commit, broker receive and decode, handler entry, business commit, and settlement per admitted message.
- `sustainableScreen` is evaluated when a positive paced p99 budget is supplied. It requires no queue drops, at least 98% of scheduled offers and admitted commits inside the offer window, at least 98% as many first entries as commits within that window, backlog growth at most 1% of the offered rate in both halves, and p99 inside budget in both commit cohorts. Backlog counts distinct outstanding committed IDs at each cutoff. The screen verdict appears separately from execution status in the CSV. `sustainableScreenReasons` names each failed clause (empty when it passes).
- `durableScreen` is the durable capacity gate of a paced run (review finding 2), since `sustainableScreen` ends at handler entry. It requires no queue drops, at least 98% as many business commits (`windowBusinessCommits`) and as many settlements (`windowSettlements`) inside the offer window as producer commits there, and `scheduledToBusinessCommitMs.p99` and `scheduledToSettlementMs.p99` inside `--durable-p99-budget-ms` (`durableScreenBudgetMs`). `durableScreenReasons` names each failed clause. `businessCommitBoundary` and `settlementBoundary` describe the two clocks: the inbox processor's return after its durable commit, and the transport settlement after it.
- The `--async-commit 1` diagnostic reports transaction-return and settlement timings with `durableScreenStatus` set to `not-applicable-async-commit` and a null `durableScreen`. PostgreSQL can return before flushing the WAL.
- `measurementScope: "load+drain"` marks reports whose `cpu`, `gc` and `boxPools` figures end when the last admitted measured message settles, before the database check. Reports without the field ended after the database check; `cpuIncludingVerification`, `gcIncludingVerification` and `boxPools.deltaIncludingVerification` keep that window. `processScopes` splits the process counters into `load` (until the producer has offered and committed everything), `drain` (until the last settlement) and `verification` (the database check, which also waits for the dispatcher's outcome saves, and the optional probes).
- `stall` holds the evidence a run mean dilutes: the longest gap between two producer commits and when it began, the expected gap at the paced rate, the longest schedule lag, and a one-second `timeline` from the start of the measured run to the last handler entry (offered, dropped, committed and entered per second, with the p99 and maximum of scheduled-to-commit for the messages scheduled in that second and of commit-to-entry for those committed in it). `stallFlag` is set when a paced run's `scheduledToProducerCommitMs.p99` is above `--stall-p99-ms`; the .NET 11 review found undisturbed runs at most 10.5 ms and disturbed ones at least 25.1 ms. Every latency summary also has `max`.
- `commitsPerMessage` is the database's commits in the measured window per admitted message, and `inboxMeanGroup` the mean inbox group of the measured cohort. `cpu` adds user and kernel CPU, JIT time and methods compiled, thread-pool work items and lock contentions over the same window as `cpuMs`; with a short `--warmup`, `jitMs` shows how much of the window's CPU is tiering. `arm` is the build's arm check, including the census of each Princz.* and client library (target framework, MVID, state-machine and runtime-async method counts) and any load gaps.
- When the runner steps down to a lower rate, the verifier checks the recorded triggers against the run ledger. A workload deadline at that rejected rate can use the arm check, runtime and source tag in `.incomplete.json`. The settlement counts must confirm overload and agree with the ledger. A measurement at the accepted rate still requires a full report.
- Failed or timed-out arms retain a nonzero exit status. With `--output`, a separate `.incomplete.json` contains observed entry latency and pending producer, handler, business commit, and settlement counts when the workload had started. Its `incompleteReason` is `workloadDeadline` when the run deadline (`--run-timeout-seconds`) or the drain deadline (`--drain-timeout-seconds`) expired, and `error` for any other failure, such as a broker or database error. `workloadDeadline` is then `{phase: "run" | "drain", seconds, settled, unfinished}`, counting the measured messages settled and not settled. `errorType` names the exception. The .NET 11 runner (`benchmarks/net11-runtime-async`) counts a deadline with unfinished messages after some settled as overload, which is a failed screen. It treats an `error` or a crash without a partial report as infrastructure, which is a missing run.
- Controlled redelivery exercises broker-specific nack or offset rewind after a durable inbox commit. Restart, coordinator rebalance, and hardware or network failure need tests in the intended deployment topology. Single-node broker confirmations and settlements have different persistence boundaries, so compare recovery before choosing a broker.

The historical fixed-order `sweep.sh` remains available for burst checks and PostgreSQL WAL counters. The matrix is the reproducible runner for paired comparisons.

```bash
bash benchmarks/Outbox.EndToEnd/sweep.sh 2
```

`run-remaining.ps1` continues the five-round `Full`, `Rabbit` and `Kafka` matrices of 4 December 2026: it runs the arms that have no passed result under `bin/matrix` and reuses the Release binary, so start it before a rebuild. `-PlanOnly` prints what is left. The results of those matrices are in [docs/performance/e2e-matrix-results-2026-12-04.md](../../docs/performance/e2e-matrix-results-2026-12-04.md).
